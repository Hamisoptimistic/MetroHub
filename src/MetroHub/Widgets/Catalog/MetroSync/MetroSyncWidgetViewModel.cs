using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetroHub.Core.Common;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Widgets.Catalog.MetroSync.Models;
using MetroHub.Widgets.Catalog.MetroSync.Services;

namespace MetroHub.Widgets.Catalog.MetroSync;

/// <summary>
/// ViewModel for the MetroSync widget.
/// Bridges Telegram long-polling updates, DPAPI vault, append-only history store,
/// thumbnail hydration, file downloads, and PC -> Phone outbound dispatch.
/// </summary>
public sealed partial class MetroSyncWidgetViewModel : WidgetViewModelBase, IWidgetContextMenuProvider
{
    public const string WidgetId = "metrosync";
    public const int MaxFeedItemCount = 200;
    public const int InitialHistoryCount = 50;
    public const int MaxTextLength = MetroSyncOutboundService.MaxTextLength;

    private readonly MetroSyncSecurity _security;
    private readonly MetroSyncHistoryStore _historyStore;
    private readonly bool _ownsHistoryStore;
    private readonly MetroSyncThumbnails _thumbnails;
    private readonly MetroSyncUpdateNormalizer _normalizer;
    private readonly ConduitEngineOptions? _engineOptions;
    private readonly string? _baseDirectory;
    private readonly Func<string, ITelegramTransport>? _transportFactory;
    private readonly TimeProvider _timeProvider;

    private readonly Action<string> _copyTextAction;
    private readonly Func<BitmapSource?> _getClipboardImageAction;
    private readonly Func<string[]?> _pickFilesAction;
    private readonly Action<string> _openUrlAction;
    private readonly Action<string> _openFileAction;
    private readonly Action<string> _showInFolderAction;
    private readonly Func<string, string?, string?> _pickSaveFileAction;
    private readonly Action<BitmapSource> _copyImageAction;

    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly CancellationToken _lifecycleToken;
    private readonly SemaphoreSlim _engineLock = new(1, 1);

    private CancellationTokenSource? _runCts;
    private HttpClient? _ownedClient;
    private ITelegramTransport? _transport;
    private MetroSyncDownloader? _downloader;
    private MetroSyncDownloader? Downloader => _downloader ??= (_transport != null ? new MetroSyncDownloader(_transport, _baseDirectory) : null);
    private MetroSyncOutboundService? _outboundService;
    private ConduitEngine? _engine;
    private Task? _consumerTask;
    private MetroSyncCredentials? _credentials;
    private long _highestAckedUpdateId;
    private volatile bool _isPaused;
    private int _disposeFlag;

    private bool IsDisposed => Volatile.Read(ref _disposeFlag) != 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _inputText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendClipboardImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(AttachFilesCommand))]
    private bool _isSending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendClipboardImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(AttachFilesCommand))]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    private bool _isPaired;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    private EngineState _engineState = EngineState.Stopped;

    public bool IsConnected => IsPaired && EngineState is EngineState.Online or EngineState.Connecting or EngineState.Backoff;

    public bool CanConnect => !IsPaired;

    public bool CanSend => !IsSending && IsPaired && !string.IsNullOrWhiteSpace(InputText);

    public bool CanSendClipboardImage => !IsSending && IsPaired;

    public bool CanAttachFiles => !IsSending && IsPaired;

    public string ProfilePhotoPath => Path.Combine(_security.DirectoryPath, "profile.jpg");

    public ObservableCollection<MetroSyncMessageItem> Items { get; } = new();

    public ObservableCollection<MetroSyncMessageItem> Feed => Items;

    public override IReadOnlyList<WidgetSize> AllowedSizes =>
    [
        WidgetSize.Full      // 8x10 only
    ];

    public Task InitializationTask { get; }

    public Action? RequestSetupDialog { get; set; }

    public event EventHandler? SetupRequested;

    public MetroSyncWidgetViewModel(TileModel model)
        : this(model, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null)
    {
    }

    internal MetroSyncWidgetViewModel(
        TileModel model,
        MetroSyncSecurity? security = null,
        MetroSyncHistoryStore? historyStore = null,
        MetroSyncThumbnails? thumbnails = null,
        MetroSyncUpdateNormalizer? normalizer = null,
        ITelegramTransport? transport = null,
        Func<string, ITelegramTransport>? transportFactory = null,
        ConduitEngineOptions? engineOptions = null,
        string? baseDirectory = null,
        Action<string>? copyTextAction = null,
        Func<BitmapSource?>? getClipboardImageAction = null,
        Func<string[]?>? pickFilesAction = null,
        Action<string>? openUrlAction = null,
        Action<string>? openFileAction = null,
        Action<string>? showInFolderAction = null,
        Func<string, string?, string?>? pickSaveFileAction = null,
        Action<BitmapSource>? copyImageAction = null,
        TimeProvider? timeProvider = null,
        Action? requestSetupDialog = null)
        : base(model)
    {
        _baseDirectory = baseDirectory;
        _security = security ?? (baseDirectory != null ? new MetroSyncSecurity(baseDirectory) : MetroSyncSecurity.Default);

        if (historyStore != null)
        {
            _historyStore = historyStore;
            _ownsHistoryStore = false;
        }
        else if (baseDirectory != null)
        {
            _historyStore = new MetroSyncHistoryStore(baseDirectory);
            _ownsHistoryStore = true;
        }
        else
        {
            _historyStore = MetroSyncHistoryStore.Default;
            _ownsHistoryStore = false;
        }

        _thumbnails = thumbnails ?? (baseDirectory != null ? new MetroSyncThumbnails(baseDirectory) : MetroSyncThumbnails.Default);
        _normalizer = normalizer ?? new MetroSyncUpdateNormalizer();
        _transport = transport;
        _transportFactory = transportFactory;
        _engineOptions = engineOptions;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _copyTextAction = copyTextAction ?? DefaultCopyText;
        _getClipboardImageAction = getClipboardImageAction ?? DefaultGetClipboardImage;
        _pickFilesAction = pickFilesAction ?? DefaultPickFiles;
        _openUrlAction = openUrlAction ?? DefaultOpenUrl;
        _openFileAction = openFileAction ?? DefaultOpenFile;
        _showInFolderAction = showInFolderAction ?? DefaultShowInFolder;
        _pickSaveFileAction = pickSaveFileAction ?? DefaultPickSaveFile;
        _copyImageAction = copyImageAction ?? DefaultCopyImage;

        RequestSetupDialog = requestSetupDialog;
        _lifecycleToken = _lifecycleCts.Token;
        InitializationTask = InitializeInternalAsync();
    }

    private void LogRedacted(Exception ex, string context) =>
        TelegramHttpTransport.LogRedacted(ex, context, _credentials?.BotToken);

    private async Task InitializeInternalAsync()
    {
        try
        {
            if (_security.TryLoadCredentials(out var credentials))
            {
                _credentials = credentials;
                await StartEngineAsync().ConfigureAwait(false);
            }
            else
            {
                RunOnUIThread(() =>
                {
                    IsPaired = false;
                    EngineState = EngineState.Stopped;
                });
            }
        }
        catch (OperationCanceledException ex)
        {
            // Initialization cancelled
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.InitializeAsyncCanceled");
        }
        catch (ObjectDisposedException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.InitializeAsyncDisposed");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncViewModel initialization failed");
            RunOnUIThread(() =>
            {
                ErrorMessage = RedactBotToken(ex.Message);
            });
        }
    }

    public async Task ConnectAsync(MetroSyncCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        _security.SaveCredentials(credentials.BotToken, credentials.AllowedUserId);
        _credentials = credentials;
        _isPaused = false;
        await StartEngineAsync().ConfigureAwait(false);
    }

    public override void Pause()
    {
        if (IsDisposed || _isPaused) return;
        _isPaused = true;
        Safe.Try(() => _runCts?.Cancel(), "MetroSyncWidgetViewModel.PauseCancelRun");
        StopForPauseAsync().FireAndForget("MetroSyncWidgetViewModel.Pause");
    }

    public override void Resume()
    {
        if (IsDisposed || !_isPaused) return;
        _isPaused = false;
        if (_credentials != null)
        {
            StartEngineAsync().FireAndForget("MetroSyncWidgetViewModel.Resume");
        }
    }

    private async Task StopForPauseAsync()
    {
        try
        {
            await _engineLock.WaitAsync(_lifecycleToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.StopForPauseWait");
            return;
        }

        try
        {
            if (IsDisposed || !_isPaused) return;
            await StopEngineCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _engineLock.Release(); } catch (ObjectDisposedException ex) { Safe.Ignore(ex, "MetroSyncWidgetViewModel.StopForPauseRelease"); }
        }
    }

    private async Task StartEngineAsync()
    {
        try
        {
            await _engineLock.WaitAsync(_lifecycleToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.StartEngineWait");
            return;
        }

        try
        {
            if (_lifecycleToken.IsCancellationRequested || IsDisposed || _isPaused) return;
            await StopEngineCoreAsync().ConfigureAwait(false);
            if (_lifecycleToken.IsCancellationRequested || IsDisposed || _isPaused) return;

            if (_credentials == null) return;

            // Load latest 50 history items if feed is empty
            if (Items.Count == 0)
            {
                var history = await _historyStore.LoadLatestAsync(InitialHistoryCount, _lifecycleToken).ConfigureAwait(false);
                if (_lifecycleToken.IsCancellationRequested || IsDisposed || _isPaused) return;

                await RunOnUIThreadAsync(() =>
                {
                    if (IsDisposed) return;
                    Items.Clear();
                    foreach (var item in history)
                    {
                        HydrateThumbnail(item);
                        HydrateFavicon(item);
                        Items.Add(item);
                    }
                    while (Items.Count > MaxFeedItemCount)
                    {
                        Items.RemoveAt(0);
                    }
                }, _lifecycleToken).ConfigureAwait(false);
            }

            if (_lifecycleToken.IsCancellationRequested || IsDisposed || _isPaused) return;

            // Create transport if not injected
            if (_transport == null)
            {
                _ownedClient = TelegramHttpTransport.CreateDedicatedClient();
                _transport = _transportFactory != null
                    ? _transportFactory(_credentials.BotToken)
                    : new TelegramHttpTransport(_ownedClient, new Uri("https://api.telegram.org"), _credentials.BotToken);
            }

            _downloader = new MetroSyncDownloader(_transport, _baseDirectory);
            _outboundService = new MetroSyncOutboundService(_transport, _normalizer, _historyStore, _thumbnails);

            long lastAck = await _historyStore.LoadLastAcknowledgedUpdateIdAsync(_lifecycleToken).ConfigureAwait(false);
            if (lastAck > Volatile.Read(ref _highestAckedUpdateId))
            {
                Volatile.Write(ref _highestAckedUpdateId, lastAck);
            }
            long initialOffset = lastAck > 0 ? lastAck + 1 : 0;

            var gate = new SenderGate(_credentials.AllowedUserId);
            var options = _engineOptions ?? new ConduitEngineOptions
            {
                InitialOffset = initialOffset
            };

            if (_lifecycleToken.IsCancellationRequested || IsDisposed || _isPaused) return;

            var runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleToken);
            _runCts = runCts;
            var runToken = runCts.Token;

            _engine = new ConduitEngine(_transport, gate, _normalizer, _historyStore, options, _timeProvider);
            _engine.StateChanged += HandleEngineStateChanged;
            _engine.OffsetChanged += HandleEngineOffsetChanged;

            var itemsReader = _engine.Items;
            _consumerTask = Task.Run(() => ConsumeEngineItemsAsync(itemsReader, runToken), runToken);
            _engine.Start();

            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                IsPaired = true;
                EngineState = _engine?.State ?? EngineState.Stopped;
            });
        }
        finally
        {
            try { _engineLock.Release(); } catch (ObjectDisposedException ex) { Safe.Ignore(ex, "MetroSyncWidgetViewModel.ReleaseEngineLock"); }
        }
    }

    private async Task StopEngineCoreAsync()
    {
        var runCts = _runCts;
        _runCts = null;
        try { runCts?.Cancel(); }
        catch (ObjectDisposedException ex) { Safe.Ignore(ex, "MetroSyncWidgetViewModel.StopCancelRun"); }

        if (_engine != null)
        {
            _engine.StateChanged -= HandleEngineStateChanged;
            _engine.OffsetChanged -= HandleEngineOffsetChanged;
            try
            {
                await _engine.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.DisposeEngineAsync");
                _engine.Dispose();
            }
            _engine = null;
        }

        if (_consumerTask != null)
        {
            try
            {
                await _consumerTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Ignored on teardown
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.TeardownConsumer");
            }
            _consumerTask = null;
        }

        try { runCts?.Dispose(); }
        catch (ObjectDisposedException ex) { Safe.Ignore(ex, "MetroSyncWidgetViewModel.DisposeRunCts"); }

        if (_ownedClient != null)
        {
            _ownedClient.Dispose();
            _ownedClient = null;
            _transport = null;
        }

        _downloader = null;
        _outboundService = null;

        RunOnUIThread(() =>
        {
            if (IsDisposed) return;
            EngineState = EngineState.Stopped;
        });
    }

    private async Task ConsumeEngineItemsAsync(ChannelReader<MetroSyncMessageItem> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    if (ct.IsCancellationRequested) return;

                    // Hydrate incoming photo thumbnails: check disk cache first, download if absent
                    if (item is ImagePayloadItem imageItem &&
                        string.IsNullOrEmpty(imageItem.ThumbnailFilePath))
                    {
                        var thumbFileId = imageItem.ThumbnailFileId ?? imageItem.FileId;
                        if (!string.IsNullOrEmpty(thumbFileId))
                        {
                            var cachedPath = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                            if (File.Exists(cachedPath))
                            {
                                imageItem.ThumbnailFilePath = cachedPath;
                            }
                            else if (_transport != null)
                            {
                                try
                                {
                                    var fileInfo = await _transport.GetFileAsync(thumbFileId, ct).ConfigureAwait(false);
                                    if (!string.IsNullOrEmpty(fileInfo.FilePath))
                                    {
                                        using var ms = new MemoryStream();
                                        await _transport.DownloadAsync(fileInfo.FilePath, ms, 20 * 1024 * 1024, ct).ConfigureAwait(false);
                                        ms.Position = 0;
                                        var thumbPath = await _thumbnails.SaveThumbnailAsync(imageItem.MessageId, ms, ct).ConfigureAwait(false);
                                        imageItem.ThumbnailFilePath = thumbPath;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    LogRedacted(ex, "Failed to hydrate incoming photo thumbnail");
                                }
                            }
                        }
                    }

                    if (ct.IsCancellationRequested || IsDisposed || _isPaused) return;
                    HydrateThumbnail(item);
                    AddToFeed(item);
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            // Normal shutdown
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.ConsumeEngineCanceled");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "Error in MetroSync engine item consumer");
        }
    }

    private void HydrateThumbnail(MetroSyncMessageItem item)
    {
        if (IsDisposed || _isPaused) return;

        if (item is ImagePayloadItem imageItem && imageItem.ThumbnailImage == null)
        {
            if (string.IsNullOrEmpty(imageItem.ThumbnailFilePath))
            {
                var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                if (File.Exists(candidate))
                {
                    imageItem.ThumbnailFilePath = candidate;
                }
            }

            if (!string.IsNullOrEmpty(imageItem.ThumbnailFilePath))
            {
                var bmp = MetroSyncThumbnails.LoadThumbnail(imageItem.ThumbnailFilePath);
                if (bmp != null)
                {
                    RunOnUIThread(() =>
                    {
                        if (!IsDisposed) imageItem.ThumbnailImage = bmp;
                    });
                }
            }
        }
    }

    internal static bool IsBlockedFaviconHost(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.IsLoopback)
        {
            return true;
        }

        var host = uri.DnsSafeHost.TrimEnd('.');
        if (string.IsNullOrEmpty(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            return ip.TryWriteBytes(b, out _) &&
                (b[0] is 0 or 10 or 127 || b[0] >= 224 ||
                 (b[0] == 169 && b[1] == 254) ||
                 (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                 (b[0] == 192 && b[1] == 168) ||
                 (b[0] == 100 && b[1] is >= 64 and <= 127));
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast ||
                (ip.TryWriteBytes(b, out _) && (b[0] & 0xFE) == 0xFC);
        }

        return false;
    }

    private void HydrateFavicon(MetroSyncMessageItem item)
    {
        if (IsDisposed || _isPaused) return;
        if (item is not TextPayloadItem textItem || !textItem.HasUrl || string.IsNullOrEmpty(textItem.FirstUrl)) return;
        if (textItem.FaviconImage != null) return;

        string url = textItem.FirstUrl;
        if (IsBlockedFaviconHost(url)) return;

        string cachedPath = WebFaviconService.GetCachedIconPath(url);
        if (!string.IsNullOrEmpty(cachedPath) && File.Exists(cachedPath))
        {
            var cachedBmp = MetroSyncThumbnails.LoadThumbnail(cachedPath, 32);
            if (cachedBmp != null)
            {
                textItem.FaviconImage = cachedBmp;
                return;
            }
        }

        var ct = _runCts?.Token ?? _lifecycleToken;
        Task.Run(async () =>
        {
            try
            {
                if (IsDisposed || _isPaused || ct.IsCancellationRequested) return;
                var result = await WebFaviconService.GetFaviconPathAsync(url, ct).ConfigureAwait(false);
                if (IsDisposed || _isPaused || ct.IsCancellationRequested) return;

                if (!string.IsNullOrEmpty(result.IconPath) && File.Exists(result.IconPath))
                {
                    var bmp = MetroSyncThumbnails.LoadThumbnail(result.IconPath, 32);
                    if (bmp != null && !IsDisposed && !_isPaused)
                    {
                        RunOnUIThread(() =>
                        {
                            if (!IsDisposed) textItem.FaviconImage = bmp;
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.FaviconFetchStopped");
            }
            catch (Exception ex)
            {
                LogRedacted(ex, "MetroSyncWidgetViewModel.FaviconFetch");
            }
        }, ct).FireAndForget("MetroSyncWidgetViewModel.FetchFavicon");
    }

    internal void AddToFeed(MetroSyncMessageItem item)
    {
        if (IsDisposed) return;
        HydrateThumbnail(item);
        HydrateFavicon(item);
        RunOnUIThread(() =>
        {
            if (IsDisposed) return;
            Items.Add(item);
            while (Items.Count > MaxFeedItemCount)
            {
                Items.RemoveAt(0);
            }
        });
    }

    private void HandleEngineStateChanged(EngineState state)
    {
        if (IsDisposed || _isPaused) return;
        RunOnUIThread(() =>
        {
            if (IsDisposed || _isPaused) return;
            if (EngineState is EngineState.Unauthorized or EngineState.Conflict or EngineState.Faulted &&
                state is EngineState.Online or EngineState.Backoff)
            {
                ErrorMessage = null;
            }

            EngineState = state;
            ErrorMessage = state switch
            {
                EngineState.Unauthorized => "Bot token unauthorized. Disconnect and reconnect.",
                EngineState.Conflict => "Another app or webhook is already using this bot.",
                EngineState.Faulted => "Sync stopped unexpectedly. Disconnect and reconnect.",
                _ => ErrorMessage
            };
        });
    }

    private void HandleEngineOffsetChanged(long newOffset)
    {
        long lastAck = newOffset - 1;
        if (lastAck <= 0 || IsDisposed) return;

        while (true)
        {
            long current = Volatile.Read(ref _highestAckedUpdateId);
            if (lastAck <= current) break;
            if (Interlocked.CompareExchange(ref _highestAckedUpdateId, lastAck, current) == current) break;
        }

        var ct = _lifecycleToken;
        Task.Run(async () =>
        {
            try
            {
                if (IsDisposed || ct.IsCancellationRequested) return;
                await _historyStore.SaveLastAcknowledgedUpdateIdAsync(Volatile.Read(ref _highestAckedUpdateId), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.PersistOffsetStopped");
            }
            catch (Exception ex)
            {
                LogRedacted(ex, "MetroSyncWidgetViewModel.PersistOffset");
            }
        }).FireAndForget("MetroSyncWidgetViewModel.PersistOffset");
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    public async Task SendAsync()
    {
        if (IsSending) return;

        var text = InputText?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        if (text.Length > MaxTextLength)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = $"Message exceeds {MaxTextLength} characters.";
            });
            return;
        }

        if (_credentials == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Not connected.";
            });
            return;
        }

        if (_outboundService == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Outbound service unavailable.";
            });
            return;
        }

        RunOnUIThread(() =>
        {
            ErrorMessage = null;
            IsSending = true;
        });

        try
        {
            var sentItem = await _outboundService.SendTextAsync(
                _credentials.AllowedUserId,
                text,
                _lifecycleToken).ConfigureAwait(false);

            RunOnUIThread(() =>
            {
                InputText = string.Empty;
                AddToFeed(sentItem);
            });
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.SendTextCanceled");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.SendText");
            RunOnUIThread(() =>
            {
                ErrorMessage = RedactBotToken(ex.Message);
            });
        }
        finally
        {
            RunOnUIThread(() =>
            {
                IsSending = false;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanSendClipboardImage))]
    public async Task SendClipboardImageAsync()
    {
        if (IsSending) return;

        var bitmap = _getClipboardImageAction();
        if (bitmap == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "No image found on clipboard.";
            });
            return;
        }

        if (_credentials == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Not connected.";
            });
            return;
        }

        if (_outboundService == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Outbound service unavailable.";
            });
            return;
        }

        RunOnUIThread(() =>
        {
            ErrorMessage = null;
            IsSending = true;
        });

        try
        {
            var sentItem = await _outboundService.SendPhotoAsync(
                _credentials.AllowedUserId,
                bitmap,
                caption: null,
                _lifecycleToken).ConfigureAwait(false);

            HydrateThumbnail(sentItem);
            AddToFeed(sentItem);
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.SendClipboardImageCanceled");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.SendClipboardImage");
            RunOnUIThread(() =>
            {
                ErrorMessage = RedactBotToken(ex.Message);
            });
        }
        finally
        {
            RunOnUIThread(() =>
            {
                IsSending = false;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanAttachFiles))]
    public async Task AttachFilesAsync()
    {
        if (IsSending) return;

        if (_credentials == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Not connected.";
            });
            return;
        }

        if (_outboundService == null)
        {
            RunOnUIThread(() =>
            {
                ErrorMessage = "Outbound service unavailable.";
            });
            return;
        }

        var files = _pickFilesAction();
        if (files == null || files.Length == 0) return;

        RunOnUIThread(() =>
        {
            ErrorMessage = null;
            IsSending = true;
        });

        try
        {
            foreach (var file in files)
            {
                try
                {
                    var sentItem = await _outboundService.SendFileAsync(
                        _credentials.AllowedUserId,
                        file,
                        caption: null,
                        _lifecycleToken).ConfigureAwait(false);

                    AddToFeed(sentItem);
                }
                catch (OperationCanceledException ex)
                {
                    Safe.Ignore(ex, "MetroSyncWidgetViewModel.AttachFileCanceled");
                    break;
                }
                catch (Exception ex)
                {
                    LogRedacted(ex, "MetroSyncWidgetViewModel.AttachFile");
                    RunOnUIThread(() =>
                    {
                        ErrorMessage = RedactBotToken(ex.Message);
                    });
                }
            }
        }
        finally
        {
            RunOnUIThread(() =>
            {
                IsSending = false;
            });
        }
    }

    [RelayCommand]
    public void CopyText(object? parameter)
    {
        string? textToCopy = null;
        if (parameter is TextPayloadItem textItem)
        {
            textToCopy = textItem.Text;
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            textToCopy = imageItem.Caption;
        }
        else if (parameter is FilePayloadItem fileItem)
        {
            textToCopy = !string.IsNullOrWhiteSpace(fileItem.Caption) ? fileItem.Caption : fileItem.FileName;
        }
        else if (parameter is string str)
        {
            textToCopy = str;
        }
        else if (parameter != null)
        {
            textToCopy = parameter.ToString();
        }

        if (string.IsNullOrEmpty(textToCopy)) return;

        _copyTextAction(textToCopy);
    }

    [RelayCommand]
    public void OpenLink(object? parameter)
    {
        string? rawUrl = null;
        if (parameter is TextPayloadItem textItem)
        {
            rawUrl = textItem.FirstUrl ?? ExtractFirstUrl(textItem.Text);
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            rawUrl = ExtractFirstUrl(imageItem.Caption);
        }
        else if (parameter is FilePayloadItem fileItem)
        {
            rawUrl = ExtractFirstUrl(fileItem.Caption);
        }
        else if (parameter is string str)
        {
            rawUrl = str;
        }
        else if (parameter is Uri uri)
        {
            rawUrl = uri.AbsoluteUri;
        }

        if (string.IsNullOrWhiteSpace(rawUrl)) return;

        string? candidate = rawUrl.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var validatedUri) ||
            (validatedUri.Scheme != Uri.UriSchemeHttp && validatedUri.Scheme != Uri.UriSchemeHttps))
        {
            candidate = ExtractFirstUrl(candidate);
            if (candidate == null ||
                !Uri.TryCreate(candidate, UriKind.Absolute, out validatedUri) ||
                (validatedUri.Scheme != Uri.UriSchemeHttp && validatedUri.Scheme != Uri.UriSchemeHttps))
            {
                return;
            }
        }

        _openUrlAction(validatedUri.AbsoluteUri);
    }

    [RelayCommand]
    public async Task DownloadFileAsync(FilePayloadItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FileId)) return;
        if (item.IsDownloading) return;
        if (item.IsDownloaded) return;

        if (item.FileSize.HasValue && item.FileSize.Value > MetroSyncDownloader.MaxDownloadSizeBytes)
        {
            RunOnUIThread(() =>
            {
                item.ErrorMessage = "Too large for bot download (20 MB limit)";
            });
            return;
        }

        var downloader = Downloader;
        if (downloader == null)
        {
            RunOnUIThread(() =>
            {
                item.ErrorMessage = "Downloader unavailable.";
            });
            return;
        }

        RunOnUIThread(() =>
        {
            item.ErrorMessage = null;
        });

        try
        {
            await downloader.DownloadFileAsync(item, ct: _lifecycleToken).ConfigureAwait(false);
        }
        catch (FileTooLargeException ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.DownloadFileTooLarge");
            RunOnUIThread(() =>
            {
                item.ErrorMessage = "Too large for bot download (20 MB limit)";
                item.IsDownloading = false;
            });
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.DownloadFileCanceled");
            RunOnUIThread(() =>
            {
                item.IsDownloading = false;
            });
        }
        catch (Exception ex)
        {
            RunOnUIThread(() =>
            {
                item.ErrorMessage = "Download failed.";
                item.IsDownloading = false;
            });
            LogRedacted(ex, "MetroSync file download failed");
        }
    }

    public async Task<string?> DownloadImageAsync(ImagePayloadItem item, bool openWhenDone = false)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FileId)) return null;
        if (item.IsDownloading) return null;
        var downloader = Downloader;
        if (downloader == null) return null;

        RunOnUIThread(() =>
        {
            item.IsDownloading = true;
            item.DownloadProgress = 0.0;
            item.ErrorMessage = null;
        });

        var progress = new Progress<double>(p =>
        {
            RunOnUIThread(() => item.DownloadProgress = p);
        });

        try
        {
            string fallbackExt = item.IsAnimation ? ".mp4" : (item.IsSticker ? ".webp" : ".jpg");
            string fallbackName = item.IsAnimation
                ? $"animation_{item.MessageId}.mp4"
                : item.IsSticker
                    ? $"sticker_{item.MessageId}.webp"
                    : $"photo_{item.MessageId}.jpg";

            string fileName = MetroSyncUpdateNormalizer.EnsureSafeMediaFileName(item.FileName, fallbackName, fallbackExt);
            var path = await downloader.DownloadFileAsync(item.FileId, fileName, declaredFileSize: null, progress: progress, ct: _lifecycleToken).ConfigureAwait(false);

            RunOnUIThread(() =>
            {
                item.LocalPath = path;
                item.IsDownloading = false;
            });

            if (openWhenDone && File.Exists(path))
            {
                RunOnUIThread(() => OpenFile(path));
            }

            return path;
        }
        catch (Exception ex)
        {
            RunOnUIThread(() =>
            {
                item.IsDownloading = false;
                item.ErrorMessage = "Download failed.";
            });
            LogRedacted(ex, "Failed to download full-resolution image");

            if (openWhenDone)
            {
                RunOnUIThread(() =>
                {
                    var thumb = item.ThumbnailFilePath ?? _thumbnails.GetThumbnailPath(item.MessageId);
                    if (File.Exists(thumb))
                    {
                        OpenFile(thumb);
                    }
                });
            }
            return null;
        }
    }

    private Task<string?> DownloadAndOpenImageAsync(ImagePayloadItem item) => DownloadImageAsync(item, openWhenDone: true);

    [RelayCommand]
    public void OpenFile(object? parameter)
    {
        string? localPath = null;
        ImagePayloadItem? sourceImageItem = null;
        if (parameter is FilePayloadItem fileItem)
        {
            localPath = fileItem.LocalPath;
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            sourceImageItem = imageItem;
            if (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath))
            {
                localPath = imageItem.LocalPath;
            }
            else if (!string.IsNullOrWhiteSpace(imageItem.FileId) && Downloader != null)
            {
                DownloadAndOpenImageAsync(imageItem).FireAndForget("MetroSyncWidgetViewModel.DownloadAndOpenImage");
                return;
            }
            else
            {
                localPath = imageItem.ThumbnailFilePath;
                if (string.IsNullOrWhiteSpace(localPath))
                {
                    var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                    if (File.Exists(candidate))
                    {
                        localPath = candidate;
                    }
                }
            }
        }
        else if (parameter is string str)
        {
            localPath = str;
        }

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return;

        var downloadsDir = Downloader?.DownloadsDirectory ??
            Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Downloads");
        var thumbnailsDir = _thumbnails?.ThumbnailsDirectory ??
            Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Thumbnails");

        var normalizedTarget = Path.GetFullPath(localPath);
        var normalizedDownloadsDir = Path.GetFullPath(downloadsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedThumbnailsDir = Path.GetFullPath(thumbnailsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!normalizedTarget.StartsWith(normalizedDownloadsDir, StringComparison.OrdinalIgnoreCase) &&
            !normalizedTarget.StartsWith(normalizedThumbnailsDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (sourceImageItem != null && !MetroSyncUpdateNormalizer.IsSafeMediaExtension(normalizedTarget))
        {
            RunOnUIThread(() => sourceImageItem.ErrorMessage = "Blocked unsafe media file.");
            return;
        }

        _openFileAction(normalizedTarget);
    }

    [RelayCommand]
    public void ShowInFolder(object? parameter)
    {
        string? localPath = null;
        if (parameter is FilePayloadItem fileItem)
        {
            localPath = fileItem.LocalPath;
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            localPath = (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath))
                ? imageItem.LocalPath
                : imageItem.ThumbnailFilePath;
            if (string.IsNullOrWhiteSpace(localPath))
            {
                var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                if (File.Exists(candidate))
                {
                    localPath = candidate;
                }
            }
        }
        else if (parameter is string str)
        {
            localPath = str;
        }

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return;

        var downloadsDir = Downloader?.DownloadsDirectory ??
            Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Downloads");
        var thumbnailsDir = _thumbnails?.ThumbnailsDirectory ??
            Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Thumbnails");

        var normalizedTarget = Path.GetFullPath(localPath);
        var normalizedDownloadsDir = Path.GetFullPath(downloadsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedThumbnailsDir = Path.GetFullPath(thumbnailsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!normalizedTarget.StartsWith(normalizedDownloadsDir, StringComparison.OrdinalIgnoreCase) &&
            !normalizedTarget.StartsWith(normalizedThumbnailsDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _showInFolderAction(normalizedTarget);
    }

    [RelayCommand]
    public async Task OpenOrDownloadFileAsync(FilePayloadItem? item)
    {
        if (item == null) return;
        if (item.IsDownloaded)
        {
            OpenFile(item);
        }
        else if (!item.IsDownloading)
        {
            await DownloadFileAsync(item).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task SaveFileAsAsync(object? parameter)
    {
        if (parameter is FilePayloadItem fileItem)
        {
            string defaultName = !string.IsNullOrWhiteSpace(fileItem.FileName)
                ? MetroSyncDownloader.SanitizeFileName(fileItem.FileName)
                : "file";

            var destination = _pickSaveFileAction(defaultName, "All files (*.*)|*.*");
            if (string.IsNullOrWhiteSpace(destination)) return;

            if (fileItem.IsDownloaded && !string.IsNullOrWhiteSpace(fileItem.LocalPath) && File.Exists(fileItem.LocalPath))
            {
                try
                {
                    SafeCopyFile(fileItem.LocalPath, destination);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to copy downloaded file to save destination");
                    RunOnUIThread(() => fileItem.ErrorMessage = "Failed to save file.");
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(fileItem.FileId)) return;
            if (fileItem.IsDownloading) return;

            if (fileItem.FileSize.HasValue && fileItem.FileSize.Value > MetroSyncDownloader.MaxDownloadSizeBytes)
            {
                RunOnUIThread(() => fileItem.ErrorMessage = "Too large for bot download (20 MB limit)");
                return;
            }

            var downloader = Downloader;
            if (downloader == null)
            {
                RunOnUIThread(() => fileItem.ErrorMessage = "Downloader unavailable.");
                return;
            }

            try
            {
                var downloadedPath = await downloader.DownloadFileAsync(fileItem, ct: _lifecycleToken).ConfigureAwait(false);
                if (File.Exists(downloadedPath))
                {
                    SafeCopyFile(downloadedPath, destination);
                }
            }
            catch (FileTooLargeException ex)
            {
                LogRedacted(ex, "MetroSyncWidgetViewModel.SaveFileAsTooLarge");
                RunOnUIThread(() =>
                {
                    fileItem.ErrorMessage = "Too large for bot download (20 MB limit)";
                    fileItem.IsDownloading = false;
                });
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.SaveFileAsCanceled");
                RunOnUIThread(() => fileItem.IsDownloading = false);
            }
            catch (Exception ex)
            {
                RunOnUIThread(() =>
                {
                    fileItem.ErrorMessage = "Download failed.";
                    fileItem.IsDownloading = false;
                });
                LogRedacted(ex, "SaveFileAs download failed");
            }
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            string fallbackExt = imageItem.IsAnimation ? ".mp4" : (imageItem.IsSticker ? ".webp" : ".jpg");
            string fallbackName = imageItem.IsAnimation
                ? $"animation_{imageItem.MessageId}.mp4"
                : imageItem.IsSticker
                    ? $"sticker_{imageItem.MessageId}.webp"
                    : $"image_{imageItem.MessageId}.jpg";

            string defaultName = MetroSyncUpdateNormalizer.EnsureSafeMediaFileName(imageItem.FileName, fallbackName, fallbackExt);
            string filter = imageItem.IsAnimation
                ? "Animation / Video (*.mp4;*.gif)|*.mp4;*.gif|All files (*.*)|*.*"
                : imageItem.IsSticker
                    ? "Sticker Image (*.webp;*.png)|*.webp;*.png|All files (*.*)|*.*"
                    : "JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|All files (*.*)|*.*";

            var destination = _pickSaveFileAction(defaultName, filter);
            if (string.IsNullOrWhiteSpace(destination)) return;

            // 1. If full resolution image is already downloaded:
            if (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath) && File.Exists(imageItem.LocalPath))
            {
                try
                {
                    SafeCopyFile(imageItem.LocalPath, destination);
                    return;
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to copy downloaded image to save destination");
                }
            }

            // 2. Download full resolution image if fileId and downloader exist:
            if (!string.IsNullOrWhiteSpace(imageItem.FileId) && Downloader != null)
            {
                var fullPath = await DownloadImageAsync(imageItem, openWhenDone: false).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
                {
                    try
                    {
                        SafeCopyFile(fullPath, destination);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Safe.Log(ex, "Failed to copy downloaded full image to save destination");
                    }
                }
            }

            // 3. Fallback to thumbnail:
            var localPath = imageItem.ThumbnailFilePath;
            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            {
                var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                if (File.Exists(candidate))
                {
                    localPath = candidate;
                }
            }

            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                try
                {
                    SafeCopyFile(localPath, destination);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to copy image to save destination");
                }
                return;
            }

            if (imageItem.ThumbnailImage is BitmapSource bmp)
            {
                try
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(destination));
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var encoder = new JpegBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    using var stream = File.Create(destination);
                    encoder.Save(stream);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to encode image to save destination");
                }
            }
        }
        else if (parameter is string path && File.Exists(path))
        {
            string defaultName = Path.GetFileName(path);
            var destination = _pickSaveFileAction(defaultName, "All files (*.*)|*.*");
            if (string.IsNullOrWhiteSpace(destination)) return;

            try
            {
                SafeCopyFile(path, destination);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "Failed to copy file to save destination");
            }
        }
    }

    private static void SafeCopyFile(string source, string destination)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.Copy(source, destination, overwrite: true);
    }

    [RelayCommand]
    public void CopyImage(object? parameter)
    {
        BitmapSource? bitmapToCopy = null;

        if (parameter is ImagePayloadItem imageItem)
        {
            if (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath) && File.Exists(imageItem.LocalPath))
            {
                try
                {
                    bitmapToCopy = MetroSyncThumbnails.LoadThumbnail(imageItem.LocalPath, maxDimension: 4096);
                }
                catch (Exception ex)
                {
                    Safe.Ignore(ex, "MetroSyncWidgetViewModel.CopyImageLoadThumbnail");
                    // fallback
                }
            }

            if (bitmapToCopy == null && imageItem.ThumbnailImage is BitmapSource bmp)
            {
                bitmapToCopy = bmp;
            }
            else if (bitmapToCopy == null)
            {
                var path = imageItem.ThumbnailFilePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
                    if (File.Exists(candidate))
                    {
                        path = candidate;
                    }
                }

                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    bitmapToCopy = MetroSyncThumbnails.LoadThumbnail(path);
                }
            }
        }
        else if (parameter is BitmapSource directBmp)
        {
            bitmapToCopy = directBmp;
        }

        if (bitmapToCopy != null)
        {
            _copyImageAction(bitmapToCopy);
        }
    }

    [RelayCommand]
    public void CopyLink(object? parameter)
    {
        string? url = null;
        if (parameter is TextPayloadItem textItem)
        {
            url = textItem.FirstUrl ?? ExtractFirstUrl(textItem.Text);
        }
        else if (parameter is string str)
        {
            url = str;
        }
        else if (parameter is Uri uri)
        {
            url = uri.AbsoluteUri;
        }

        if (!string.IsNullOrEmpty(url))
        {
            _copyTextAction(url);
        }
    }

    [RelayCommand]
    public async Task DisconnectAsync()
    {
        try
        {
            _security.Delete();
            _historyStore.DeleteState();
            try
            {
                var profilePath = ProfilePhotoPath;
                if (File.Exists(profilePath))
                {
                    File.Delete(profilePath);
                }
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "MetroSyncWidgetViewModel.DeleteProfilePhoto");
            }

            await _engineLock.WaitAsync(_lifecycleToken).ConfigureAwait(false);
            try
            {
                await StopEngineCoreAsync().ConfigureAwait(false);
                _credentials = null;
                Volatile.Write(ref _highestAckedUpdateId, 0);

                RunOnUIThread(() =>
                {
                    Items.Clear();
                    IsPaired = false;
                    EngineState = EngineState.Stopped;
                    ErrorMessage = null;
                });
            }
            finally
            {
                try { _engineLock.Release(); } catch (ObjectDisposedException ex) { Safe.Ignore(ex, "MetroSyncWidgetViewModel.DisconnectReleaseLock"); }
            }
        }
        catch (OperationCanceledException ex)
        {
            // Normal teardown cancellation
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.DisconnectCanceled");
        }
        catch (ObjectDisposedException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.DisconnectDisposed");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSync Disconnect failed");
            RunOnUIThread(() =>
            {
                ErrorMessage = RedactBotToken(ex.Message);
            });
        }
    }

    [RelayCommand]
    public void OpenSetup()
    {
        RequestSetupDialog?.Invoke();
        SetupRequested?.Invoke(this, EventArgs.Empty);
    }

    public IEnumerable<Control> GetContextMenuItems()
    {
        if (IsPaired)
        {
            yield return WidgetMenu.Item("Disconnect", SymbolRegular.PlugDisconnected24, () => DisconnectCommand.Execute(null), isDestructive: true);
        }
        else
        {
            yield return WidgetMenu.Item("Connect...", SymbolRegular.PlugConnected24, () => OpenSetup());
        }
    }

    public static string? ExtractFirstUrl(string? text) => TextPayloadItem.ExtractFirstUrl(text);

    public static string RedactBotToken(string text, string? botToken = null) =>
        TelegramHttpTransport.RedactBotToken(text, botToken);

    public string RedactBotToken(string text) => RedactBotToken(text, _credentials?.BotToken);

    private static void RunOnUIThread(Action action)
    {
        var app = Application.Current;
        var dispatcher = app?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && dispatcher.Thread.IsAlive)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.InvokeAsync(action, DispatcherPriority.Background).FireAndForget("MetroSyncWidgetViewModel.RunOnUIThread");
            }
        }
        else
        {
            action();
        }
    }

    private static async Task RunOnUIThreadAsync(Action action, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;

        var app = Application.Current;
        var dispatcher = app?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && dispatcher.Thread.IsAlive)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                await dispatcher.InvokeAsync(action, DispatcherPriority.Background, ct);
            }
        }
        else
        {
            action();
        }
    }

    private static void DefaultCopyText(string text)
    {
        Action copyAction = () =>
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return;
                }
                catch (COMException) when (i < 4)
                {
                    Thread.Sleep(20);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to copy text to Windows clipboard");
                    return;
                }
            }
        };

        var app = Application.Current;
        var dispatcher = app?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && dispatcher.Thread.IsAlive)
        {
            if (dispatcher.CheckAccess()) copyAction();
            else dispatcher.InvokeAsync(copyAction, DispatcherPriority.Background).FireAndForget("MetroSyncWidgetViewModel.DefaultCopyText");
        }
        else
        {
            copyAction();
        }
    }

    private static BitmapSource? DefaultGetClipboardImage()
    {
        return SafeClipboard.TryGetFrozenImage(SafeClipboard.GetDataObject());
    }

    private static string[]? DefaultPickFiles()
    {
        using var _ = MainWindow.EnterDialogScope();
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = "All files (*.*)|*.*",
            CheckFileExists = true
        };
        var owner = Application.Current?.MainWindow;
        bool? result = owner != null && owner.Dispatcher.CheckAccess()
            ? dialog.ShowDialog(owner)
            : dialog.ShowDialog();
        return result == true ? dialog.FileNames : null;
    }

    private static void DefaultOpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "Failed to open URL in default browser");
        }
    }

    private static void DefaultOpenFile(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "Failed to open file via default shell verb");
        }
    }

    private static void DefaultShowInFolder(string filePath)
    {
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = false
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "Failed to select file in Windows Explorer");
        }
    }

    private static string? DefaultPickSaveFile(string defaultFileName, string? filter = null)
    {
        using var _ = MainWindow.EnterDialogScope();

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            var owner = Application.Current?.MainWindow;
            return ShowDialogCore(defaultFileName, filter, owner != null && owner.Dispatcher.CheckAccess() ? owner : null);
        }

        string? result = null;
        var thread = new Thread(() =>
        {
            result = ShowDialogCore(defaultFileName, filter, null);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;

        static string? ShowDialogCore(string fileName, string? fileFilter, Window? owner)
        {
            var ext = Path.GetExtension(fileName);
            var defaultExt = !string.IsNullOrEmpty(ext) ? ext.TrimStart('.') : "bin";
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = fileName,
                DefaultExt = defaultExt,
                Filter = fileFilter ?? "All files (*.*)|*.*",
                OverwritePrompt = true
            };
            bool? shown = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            return shown == true ? dialog.FileName : null;
        }
    }

    private static void DefaultCopyImage(BitmapSource image)
    {
        if (image == null) return;

        Action copyAction = () =>
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetImage(image);
                    return;
                }
                catch (COMException) when (i < 4)
                {
                    Thread.Sleep(20);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to copy image to Windows clipboard");
                    return;
                }
            }
        };

        var app = Application.Current;
        var dispatcher = app?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && dispatcher.Thread.IsAlive)
        {
            if (dispatcher.CheckAccess()) copyAction();
            else dispatcher.InvokeAsync(copyAction, DispatcherPriority.Background).FireAndForget("MetroSyncWidgetViewModel.DefaultCopyImage");
        }
        else
        {
            copyAction();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0) return;

        if (disposing)
        {
            var runCts = Interlocked.Exchange(ref _runCts, null);
            Safe.Try(() => runCts?.Cancel(), "MetroSyncWidgetViewModel.DisposeCancelRun");
            Safe.Try(_lifecycleCts.Cancel, "MetroSyncWidgetViewModel.DisposeCancelLifecycle");

            var engine = Interlocked.Exchange(ref _engine, null);
            if (engine != null)
            {
                engine.StateChanged -= HandleEngineStateChanged;
                engine.OffsetChanged -= HandleEngineOffsetChanged;
                engine.Dispose();
            }

            if (_consumerTask is { IsFaulted: true } faulted)
            {
                _ = faulted.Exception;
            }

            var pending = new List<Task>(3);
            if (InitializationTask is { IsCompleted: false } initTask) pending.Add(initTask);
            if (_consumerTask is { IsCompleted: false } consumer) pending.Add(consumer);
            if (engine?.Completion is { IsCompleted: false } engineComp) pending.Add(engineComp);
            _consumerTask = null;

            var ownedClient = Interlocked.Exchange(ref _ownedClient, null);
            _transport = null;
            _downloader = null;
            _outboundService = null;
            var historyStore = _ownsHistoryStore ? _historyStore : null;

            void CleanupDisposables()
            {
                ownedClient?.Dispose();
                historyStore?.Dispose();
                runCts?.Dispose();
                _lifecycleCts.Dispose();
                _engineLock.Dispose();
            }

            if (pending.Count == 0)
            {
                CleanupDisposables();
            }
            else
            {
                _ = Task.WhenAll(pending).ContinueWith(
                    static (t, state) =>
                    {
                        if (t.IsFaulted) _ = t.Exception;
                        ((Action)state!)();
                    },
                    (Action)CleanupDisposables,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        base.Dispose(disposing);
    }
}