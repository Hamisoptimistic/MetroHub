using System;
using System.Collections.Concurrent;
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
using CommunityToolkit.Mvvm.Messaging;
using MetroHub.Core.Common;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Widgets.Catalog.MetroSync.Models;
using MetroHub.Widgets.Catalog.MetroSync.Services;
using MetroHub.Widgets.Messaging;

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
    private readonly ConcurrentDictionary<MetroSyncMessageItem, CancellationTokenSource> _sendCtsMap = new();
    private readonly ConcurrentDictionary<MetroSyncMessageItem, CancellationTokenSource> _downloadCtsMap = new();
    private int _activeSendCount;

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
    private bool _isSending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendClipboardImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(AttachFilesCommand))]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsFatalEngineError))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    private bool _isPaired;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendClipboardImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(AttachFilesCommand))]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsFatalEngineError))]
    private EngineState _engineState = EngineState.Stopped;

    public bool IsConnected => IsPaired && EngineState == EngineState.Online;

    public bool IsConnecting => IsPaired && EngineState == EngineState.Connecting;

    public bool IsFatalEngineError => IsPaired && EngineState is EngineState.Unauthorized or EngineState.Conflict or EngineState.Faulted;

    public bool CanConnect => !IsPaired;

    public bool CanSend => IsPaired && !IsFatalEngineError && !string.IsNullOrWhiteSpace(InputText);

    public bool CanSendClipboardImage => IsPaired && !IsFatalEngineError;

    public bool CanAttachFiles => IsPaired && !IsFatalEngineError;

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

        _copyTextAction = copyTextAction ?? (text => ExecuteClipboardAction(() => Clipboard.SetText(text), "Failed to copy text to Windows clipboard", "Failed to copy text to clipboard."));
        _getClipboardImageAction = getClipboardImageAction ?? DefaultGetClipboardImage;
        _pickFilesAction = pickFilesAction ?? DefaultPickFiles;
        _openUrlAction = openUrlAction ?? DefaultOpenUrl;
        _openFileAction = openFileAction ?? DefaultOpenFile;
        _showInFolderAction = showInFolderAction ?? DefaultShowInFolder;
        _pickSaveFileAction = pickSaveFileAction ?? DefaultPickSaveFile;
        _copyImageAction = copyImageAction ?? (image => ExecuteClipboardAction(() => Clipboard.SetImage(image), "Failed to copy image to Windows clipboard", "Failed to copy image to clipboard."));

        RequestSetupDialog = requestSetupDialog;
        _lifecycleToken = _lifecycleCts.Token;
        if (baseDirectory == null)
        {
            WidgetMessenger.Default.Register<MetroSyncWidgetViewModel, MetroSyncOutboundSentMessage>(
                this,
                static (r, msg) => r.OnExternalOutboundSent(msg.Item));
        }
        InitializationTask = InitializeInternalAsync();
    }

    private void OnExternalOutboundSent(MetroSyncMessageItem item)
    {
        if (IsDisposed) return;

        HydrateFavicon(item);
        var thumbBmp = TryPrepareThumbnail(item);

        RunOnUIThread(() =>
        {
            if (IsDisposed || Items.Any(i => i.MessageId == item.MessageId)) return;
            if (item is ImagePayloadItem imageItem && thumbBmp != null && imageItem.ThumbnailImage == null)
            {
                imageItem.ThumbnailImage = thumbBmp;
            }
            AddItemOnUIThread(item);
        });
    }

    private void LogRedacted(Exception ex, string context) =>
        TelegramHttpTransport.LogRedacted(ex, context, _credentials?.BotToken);

    private async Task InitializeInternalAsync()
    {
        try
        {
            if (_security.TryLoadCredentials(out var credentials, out var loadStatus))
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
                    if (loadStatus == CredentialLoadStatus.Corrupted)
                    {
                        ErrorMessage = "Your saved login couldn't be opened. Please reconnect.";
                    }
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
                ErrorMessage = FormatUserError(ex);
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
                                    else
                                    {
                                        RunOnUIThread(() =>
                                        {
                                            if (!IsDisposed) imageItem.ErrorMessage = "Failed to load thumbnail.";
                                        });
                                    }
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    LogRedacted(ex, "Failed to hydrate incoming photo thumbnail");
                                    RunOnUIThread(() =>
                                    {
                                        if (!IsDisposed) imageItem.ErrorMessage = "Failed to load thumbnail.";
                                    });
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

    private BitmapImage? TryPrepareThumbnail(MetroSyncMessageItem item)
    {
        if (IsDisposed || _isPaused) return null;
        if (item is not ImagePayloadItem imageItem || imageItem.ThumbnailImage != null) return null;

        if (string.IsNullOrEmpty(imageItem.ThumbnailFilePath))
        {
            var candidate = _thumbnails.GetThumbnailPath(imageItem.MessageId);
            if (File.Exists(candidate))
            {
                imageItem.ThumbnailFilePath = candidate;
            }
        }

        return !string.IsNullOrEmpty(imageItem.ThumbnailFilePath)
            ? MetroSyncThumbnails.LoadThumbnail(imageItem.ThumbnailFilePath)
            : null;
    }

    private void HydrateThumbnail(MetroSyncMessageItem item)
    {
        var bmp = TryPrepareThumbnail(item);
        if (bmp != null && item is ImagePayloadItem imageItem)
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) imageItem.ThumbnailImage = bmp;
            });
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
        RunOnUIThread(() => AddItemOnUIThread(item));
    }

    private void AddItemOnUIThread(MetroSyncMessageItem item)
    {
        if (IsDisposed) return;
        Items.Add(item);
        while (Items.Count > MaxFeedItemCount)
        {
            Items.RemoveAt(0);
        }
    }

    private void HandleEngineStateChanged(EngineState state)
    {
        if (IsDisposed || _isPaused) return;
        RunOnUIThread(() =>
        {
            if (IsDisposed || _isPaused) return;
            if (EngineState is EngineState.Unauthorized or EngineState.Conflict or EngineState.Faulted &&
                state is EngineState.Online or EngineState.Backoff or EngineState.Connecting)
            {
                ErrorMessage = null;
            }

            EngineState = state;
            ErrorMessage = state switch
            {
                EngineState.Unauthorized => "Bot token is no longer valid. Disconnect and reconnect.",
                EngineState.Conflict => "This bot is already connected somewhere else. Disconnect the other app and try again.",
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

    private void UpdateActiveSendCount(int delta)
    {
        bool sending = Interlocked.Add(ref _activeSendCount, delta) > 0;
        RunOnUIThread(() =>
        {
            if (!IsDisposed) IsSending = sending;
        });
    }

    private CancellationTokenSource? TrackOperation(
        ConcurrentDictionary<MetroSyncMessageItem, CancellationTokenSource> map,
        MetroSyncMessageItem item)
    {
        if (IsDisposed || _lifecycleToken.IsCancellationRequested) return null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleToken);
        if (map.TryGetValue(item, out var existing))
        {
            Safe.Try(existing.Cancel, "MetroSyncWidgetViewModel.ReplaceTrackedOperation");
        }
        map[item] = cts;
        if (IsDisposed || _lifecycleToken.IsCancellationRequested)
        {
            UntrackOperation(map, item, cts);
            return null;
        }
        return cts;
    }

    private static void UntrackOperation(
        ConcurrentDictionary<MetroSyncMessageItem, CancellationTokenSource> map,
        MetroSyncMessageItem item,
        CancellationTokenSource cts)
    {
        map.TryRemove(new KeyValuePair<MetroSyncMessageItem, CancellationTokenSource>(item, cts));
        Safe.Try(cts.Dispose, "MetroSyncWidgetViewModel.DisposeTrackedOperation");
    }

    private static void CancelAllTracked(ConcurrentDictionary<MetroSyncMessageItem, CancellationTokenSource> map)
    {
        foreach (var cts in map.Values)
        {
            Safe.Try(cts.Cancel, "MetroSyncWidgetViewModel.CancelTrackedOperation");
        }
    }

    private static string FormatUserError(Exception ex) => ex switch
    {
        TelegramApiException { ErrorCode: 401 or 404 } => "Bot token not accepted. Check it and try again.",
        TelegramApiException { ErrorCode: 409 } => "Bot is already in use by another app.",
        HttpRequestException or TimeoutException or IOException or SocketException
            => "Can't reach Telegram. Check your internet connection.",
        _ => "Something went wrong. Try again."
    };

    private static string FormatSendError(Exception ex) => ex switch
    {
        FileTooLargeException => ex.Message,
        FileNotFoundException => "File was not found.",
        TimeoutException => "Upload timed out. Check your connection and retry.",
        HttpRequestException => "Can't reach Telegram. Check your internet connection.",
        TelegramApiException { ErrorCode: 401 or 404 } => "Bot token not accepted. Check it and try again.",
        TelegramApiException { ErrorCode: 409 } => "Bot is already in use by another app.",
        _ => "Something went wrong. Try again."
    };

    private bool EnsureOutboundReady(out long chatId, out MetroSyncOutboundService outbound)
    {
        if (_credentials == null)
        {
            RunOnUIThread(() => ErrorMessage = "Not connected.");
            chatId = 0;
            outbound = null!;
            return false;
        }

        if (_outboundService == null)
        {
            RunOnUIThread(() => ErrorMessage = "Not ready to send yet. Try again.");
            chatId = 0;
            outbound = null!;
            return false;
        }

        chatId = _credentials.AllowedUserId;
        outbound = _outboundService;
        return true;
    }

    private async Task<bool> ExecutePendingSendAsync(
        MetroSyncMessageItem pending,
        Func<IProgress<double>, CancellationToken, Task<MetroSyncMessageItem>> sendWork,
        Action? beforeInsertOnUi = null)
    {
        var itemCts = TrackOperation(_sendCtsMap, pending);
        if (itemCts == null) return false;

        UpdateActiveSendCount(1);
        try
        {
            await RunOnUIThreadAsync(() =>
            {
                if (IsDisposed) return;
                beforeInsertOnUi?.Invoke();
                if (!Items.Contains(pending))
                {
                    AddItemOnUIThread(pending);
                }
            }, _lifecycleToken).ConfigureAwait(false);

            var progress = new Progress<double>(p =>
            {
                RunOnUIThread(() =>
                {
                    if (!IsDisposed) pending.SendProgress = Math.Clamp(p, 0.0, 1.0);
                });
            });

            var sentItem = await sendWork(progress, itemCts.Token).ConfigureAwait(false);
            HydrateFavicon(sentItem);
            var thumbBmp = TryPrepareThumbnail(sentItem);

            await RunOnUIThreadAsync(() =>
            {
                if (IsDisposed) return;
                if (sentItem is ImagePayloadItem imageItem && thumbBmp != null && imageItem.ThumbnailImage == null)
                {
                    imageItem.ThumbnailImage = thumbBmp;
                }

                int idx = Items.IndexOf(pending);
                if (idx >= 0)
                {
                    Items[idx] = sentItem;
                }
                else
                {
                    AddItemOnUIThread(sentItem);
                }
            }, _lifecycleToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.SendCanceled");
            RunOnUIThread(() =>
            {
                if (!IsDisposed) Items.Remove(pending);
            });
            return !_lifecycleToken.IsCancellationRequested && !IsDisposed;
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.Send");
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                pending.IsSending = false;
                pending.SendProgress = 0.0;
                pending.SendErrorMessage = FormatSendError(ex);
            });
            return true;
        }
        finally
        {
            UntrackOperation(_sendCtsMap, pending, itemCts);
            UpdateActiveSendCount(-1);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    public async Task SendAsync()
    {
        var text = InputText?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        if (text.Length > MaxTextLength)
        {
            RunOnUIThread(() => ErrorMessage = $"Message exceeds {MaxTextLength} characters.");
            return;
        }

        if (!EnsureOutboundReady(out var chatId, out var outbound)) return;

        var pending = new TextPayloadItem
        {
            Text = text,
            IsOutgoing = true,
            IsSending = true,
            SendProgress = 0.0,
            Timestamp = DateTimeOffset.UtcNow
        };

        await ExecutePendingSendAsync(
            pending,
            async (_, ct) => await outbound.SendTextAsync(chatId, text, ct).ConfigureAwait(false),
            beforeInsertOnUi: () =>
            {
                ErrorMessage = null;
                InputText = string.Empty;
            }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanSendClipboardImage), AllowConcurrentExecutions = true)]
    public async Task SendClipboardImageAsync()
    {
        var bitmap = _getClipboardImageAction();
        if (bitmap == null)
        {
            RunOnUIThread(() => ErrorMessage = "No image found on clipboard.");
            return;
        }

        if (!EnsureOutboundReady(out var chatId, out var outbound)) return;

        var safeBitmap = MetroSyncThumbnails.EnsureThreadSafeBitmap(bitmap);
        var pending = new ImagePayloadItem
        {
            IsOutgoing = true,
            IsSending = true,
            SendProgress = 0.0,
            Timestamp = DateTimeOffset.UtcNow,
            PendingBitmap = safeBitmap,
            ThumbnailImage = safeBitmap
        };

        await ExecutePendingSendAsync(
            pending,
            async (progress, ct) => await outbound.SendPhotoAsync(chatId, safeBitmap, caption: null, progress, ct).ConfigureAwait(false),
            beforeInsertOnUi: () => ErrorMessage = null).ConfigureAwait(false);
    }

    private static MetroSyncMessageItem CreatePendingFileItem(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        bool exists = File.Exists(filePath);
        long? fileSize = exists ? new FileInfo(filePath).Length : null;
        var ext = Path.GetExtension(filePath);
        bool isPhoto = exists &&
                       fileSize is > 0 and <= MetroSyncOutboundService.MaxPhotoSizeBytes &&
                       (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase));

        if (isPhoto)
        {
            return new ImagePayloadItem
            {
                IsOutgoing = true,
                IsSending = true,
                SendProgress = 0.0,
                Timestamp = DateTimeOffset.UtcNow,
                FileName = fileName,
                PendingFilePath = filePath
            };
        }

        return new FilePayloadItem
        {
            IsOutgoing = true,
            IsSending = true,
            SendProgress = 0.0,
            Timestamp = DateTimeOffset.UtcNow,
            FileName = fileName,
            FileSize = fileSize,
            LocalPath = exists ? filePath : null,
            PendingFilePath = filePath
        };
    }

    [RelayCommand(CanExecute = nameof(CanAttachFiles), AllowConcurrentExecutions = true)]
    public async Task AttachFilesAsync()
    {
        if (!EnsureOutboundReady(out var chatId, out var outbound)) return;

        var files = _pickFilesAction();
        if (files == null || files.Length == 0) return;

        RunOnUIThread(() => ErrorMessage = null);

        foreach (var file in files)
        {
            var pending = CreatePendingFileItem(file);
            bool shouldContinue = await ExecutePendingSendAsync(
                pending,
                (progress, ct) => outbound.SendFileAsync(chatId, file, caption: null, progress, ct)).ConfigureAwait(false);

            if (!shouldContinue) break;
        }
    }

    [RelayCommand]
    public void CancelSend(MetroSyncMessageItem? item)
    {
        if (item == null) return;
        if (_sendCtsMap.TryGetValue(item, out var cts))
        {
            Safe.Try(cts.Cancel, "MetroSyncWidgetViewModel.CancelSend");
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RetrySendAsync(MetroSyncMessageItem? item)
    {
        if (item == null || item.IsSending || IsFatalEngineError) return;
        if (!EnsureOutboundReady(out var chatId, out var outbound)) return;

        Func<IProgress<double>, CancellationToken, Task<MetroSyncMessageItem>>? work = item switch
        {
            TextPayloadItem textItem when !string.IsNullOrWhiteSpace(textItem.Text) =>
                async (_, ct) => await outbound.SendTextAsync(chatId, textItem.Text, ct).ConfigureAwait(false),
            ImagePayloadItem imageItem when imageItem.PendingBitmap != null =>
                async (progress, ct) => await outbound.SendPhotoAsync(chatId, imageItem.PendingBitmap, imageItem.Caption, progress, ct).ConfigureAwait(false),
            ImagePayloadItem imageItem when !string.IsNullOrWhiteSpace(imageItem.PendingFilePath) =>
                (progress, ct) => outbound.SendFileAsync(chatId, imageItem.PendingFilePath, imageItem.Caption, progress, ct),
            FilePayloadItem fileItem when !string.IsNullOrWhiteSpace(fileItem.PendingFilePath) =>
                (progress, ct) => outbound.SendFileAsync(chatId, fileItem.PendingFilePath, fileItem.Caption, progress, ct),
            _ => null
        };

        if (work == null)
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) item.SendErrorMessage = "Cannot retry this item.";
            });
            return;
        }

        await ExecutePendingSendAsync(
            item,
            work,
            beforeInsertOnUi: () =>
            {
                item.SendErrorMessage = null;
                item.SendProgress = 0.0;
                item.IsSending = true;
            }).ConfigureAwait(false);
    }

    [RelayCommand]
    public void DismissSendError(MetroSyncMessageItem? item)
    {
        if (item == null || item.IsSending) return;
        RunOnUIThread(() =>
        {
            if (!IsDisposed) Items.Remove(item);
        });
    }

    private void SetActionError(object? parameter, string message)
    {
        RunOnUIThread(() =>
        {
            if (IsDisposed) return;
            if (parameter is FilePayloadItem fileItem) fileItem.ErrorMessage = message;
            else if (parameter is ImagePayloadItem imageItem) imageItem.ErrorMessage = message;
            ErrorMessage = message;
        });
    }

    [RelayCommand]
    public void CopyText(object? parameter)
    {
        string? textToCopy = parameter switch
        {
            TextPayloadItem textItem => textItem.Text,
            ImagePayloadItem imageItem => imageItem.Caption,
            FilePayloadItem fileItem => !string.IsNullOrWhiteSpace(fileItem.Caption) ? fileItem.Caption : fileItem.FileName,
            string str => str,
            not null => parameter.ToString(),
            _ => null
        };

        if (string.IsNullOrEmpty(textToCopy))
        {
            RunOnUIThread(() => ErrorMessage = "Nothing to copy.");
            return;
        }

        try
        {
            _copyTextAction(textToCopy);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.CopyText");
            RunOnUIThread(() => ErrorMessage = "Failed to copy text to clipboard.");
        }
    }

    [RelayCommand]
    public void OpenLink(object? parameter)
    {
        string? rawUrl = parameter switch
        {
            TextPayloadItem textItem => textItem.FirstUrl ?? ExtractFirstUrl(textItem.Text),
            ImagePayloadItem imageItem => ExtractFirstUrl(imageItem.Caption),
            FilePayloadItem fileItem => ExtractFirstUrl(fileItem.Caption),
            string str => str,
            Uri uri => uri.AbsoluteUri,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            RunOnUIThread(() => ErrorMessage = "No valid web link found.");
            return;
        }

        string? candidate = rawUrl.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var validatedUri) ||
            (validatedUri.Scheme != Uri.UriSchemeHttp && validatedUri.Scheme != Uri.UriSchemeHttps))
        {
            candidate = ExtractFirstUrl(candidate);
            if (candidate == null ||
                !Uri.TryCreate(candidate, UriKind.Absolute, out validatedUri) ||
                (validatedUri.Scheme != Uri.UriSchemeHttp && validatedUri.Scheme != Uri.UriSchemeHttps))
            {
                RunOnUIThread(() => ErrorMessage = "Blocked or invalid web link.");
                return;
            }
        }

        try
        {
            _openUrlAction(validatedUri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.OpenLink");
            RunOnUIThread(() => ErrorMessage = "Failed to open link.");
        }
    }

    private async Task PersistLocalPathBestEffortAsync(MetroSyncMessageItem item)
    {
        try
        {
            if (!IsDisposed && !_lifecycleToken.IsCancellationRequested)
            {
                await _historyStore.UpdateLocalPathAsync(item, _lifecycleToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.PersistLocalPathCanceled");
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.PersistLocalPath");
        }
    }

    [RelayCommand]
    public void CancelDownload(MetroSyncMessageItem? item)
    {
        if (item == null) return;
        if (_downloadCtsMap.TryGetValue(item, out var cts))
        {
            Safe.Try(cts.Cancel, "MetroSyncWidgetViewModel.CancelDownload");
        }
    }

    private async Task<string?> DownloadFileCoreAsync(FilePayloadItem item)
    {
        if (string.IsNullOrWhiteSpace(item.FileId) || item.IsDownloading || item.IsDownloaded) return null;

        if (item.FileSize.HasValue && item.FileSize.Value > MetroSyncDownloader.MaxDownloadSizeBytes)
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) item.ErrorMessage = "File is over the 20 MB limit";
            });
            return null;
        }

        var downloader = Downloader;
        if (downloader == null)
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) item.ErrorMessage = "Can't download right now. Try again.";
            });
            return null;
        }

        var itemCts = TrackOperation(_downloadCtsMap, item);
        if (itemCts == null) return null;

        RunOnUIThread(() =>
        {
            if (!IsDisposed) item.ErrorMessage = null;
        });

        try
        {
            var path = await downloader.DownloadFileAsync(item, ct: itemCts.Token).ConfigureAwait(false);
            await PersistLocalPathBestEffortAsync(item).ConfigureAwait(false);
            return path;
        }
        catch (FileTooLargeException ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.DownloadFileTooLarge");
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.ErrorMessage = "File is over the 20 MB limit";
                item.IsDownloading = false;
            });
            return null;
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.DownloadFileCanceled");
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.DownloadProgress = 0.0;
                item.IsDownloading = false;
            });
            return null;
        }
        catch (Exception ex)
        {
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.ErrorMessage = "Download failed.";
                item.IsDownloading = false;
            });
            LogRedacted(ex, "MetroSync file download failed");
            return null;
        }
        finally
        {
            UntrackOperation(_downloadCtsMap, item, itemCts);
        }
    }

    [RelayCommand]
    public async Task DownloadFileAsync(FilePayloadItem? item)
    {
        if (item == null) return;
        await DownloadFileCoreAsync(item).ConfigureAwait(false);
    }

    public async Task<string?> DownloadImageAsync(ImagePayloadItem item, bool openWhenDone = false)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FileId) || item.IsDownloading) return null;

        var downloader = Downloader;
        if (downloader == null)
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) item.ErrorMessage = "Can't download right now. Try again.";
            });
            return null;
        }

        var itemCts = TrackOperation(_downloadCtsMap, item);
        if (itemCts == null) return null;

        await RunOnUIThreadAsync(() =>
        {
            if (IsDisposed) return;
            item.IsDownloading = true;
            item.DownloadProgress = 0.0;
            item.ErrorMessage = null;
        }, _lifecycleToken).ConfigureAwait(false);

        var progress = new Progress<double>(p =>
        {
            RunOnUIThread(() =>
            {
                if (!IsDisposed) item.DownloadProgress = p;
            });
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
            var path = await downloader.DownloadFileAsync(item.FileId, fileName, declaredFileSize: null, progress: progress, ct: itemCts.Token).ConfigureAwait(false);

            await RunOnUIThreadAsync(() =>
            {
                if (IsDisposed) return;
                item.LocalPath = path;
                item.DownloadProgress = 1.0;
                item.IsDownloading = false;
            }, _lifecycleToken).ConfigureAwait(false);

            await PersistLocalPathBestEffortAsync(item).ConfigureAwait(false);

            if (openWhenDone && File.Exists(path))
            {
                RunOnUIThread(() => OpenFile(path));
            }

            return path;
        }
        catch (FileTooLargeException ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.DownloadImageTooLarge");
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.IsDownloading = false;
                item.ErrorMessage = "File is over the 20 MB limit";
            });
            return null;
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncWidgetViewModel.DownloadImageCanceled");
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.DownloadProgress = 0.0;
                item.IsDownloading = false;
            });
            return null;
        }
        catch (Exception ex)
        {
            RunOnUIThread(() =>
            {
                if (IsDisposed) return;
                item.IsDownloading = false;
                item.ErrorMessage = "Download failed.";
            });
            LogRedacted(ex, "Failed to download full-resolution image");
            return null;
        }
        finally
        {
            UntrackOperation(_downloadCtsMap, item, itemCts);
        }
    }

    private Task<string?> DownloadAndOpenImageAsync(ImagePayloadItem item) => DownloadImageAsync(item, openWhenDone: true);

    private bool TryResolveLocalFile(
        object? parameter,
        bool allowImageDownload,
        out string? normalizedTarget,
        out bool handledAsync)
    {
        normalizedTarget = null;
        handledAsync = false;

        string? localPath = null;
        bool isOutgoing = false;
        ImagePayloadItem? sourceImageItem = null;

        if (parameter is FilePayloadItem fileItem)
        {
            localPath = fileItem.LocalPath;
            isOutgoing = fileItem.IsOutgoing;
        }
        else if (parameter is ImagePayloadItem imageItem)
        {
            sourceImageItem = imageItem;
            isOutgoing = imageItem.IsOutgoing;
            if (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath))
            {
                localPath = imageItem.LocalPath;
            }
            else if (allowImageDownload && !string.IsNullOrWhiteSpace(imageItem.FileId) && Downloader != null)
            {
                DownloadAndOpenImageAsync(imageItem).FireAndForget("MetroSyncWidgetViewModel.DownloadAndOpenImage");
                handledAsync = true;
                return false;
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

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            SetActionError(parameter, "File not found.");
            return false;
        }

        var target = Path.GetFullPath(localPath);
        if (!isOutgoing)
        {
            var downloadsDir = Downloader?.DownloadsDirectory ??
                Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Downloads");
            var thumbnailsDir = _thumbnails?.ThumbnailsDirectory ??
                Path.Combine(_baseDirectory ?? Path.Combine(AppPaths.AppDataDir, "MetroSync"), "Thumbnails");

            var normalizedDownloadsDir = Path.GetFullPath(downloadsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var normalizedThumbnailsDir = Path.GetFullPath(thumbnailsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!target.StartsWith(normalizedDownloadsDir, StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(normalizedThumbnailsDir, StringComparison.OrdinalIgnoreCase))
            {
                SetActionError(parameter, "Can't open this file");
                return false;
            }
        }

        if (sourceImageItem != null && !MetroSyncUpdateNormalizer.IsSafeMediaExtension(target))
        {
            RunOnUIThread(() => sourceImageItem.ErrorMessage = "Can't copy this image");
            return false;
        }

        normalizedTarget = target;
        return true;
    }

    [RelayCommand]
    public void OpenFile(object? parameter)
    {
        if (!TryResolveLocalFile(parameter, allowImageDownload: true, out var target, out var handledAsync) || handledAsync || target == null)
        {
            return;
        }

        try
        {
            _openFileAction(target);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.OpenFile");
            SetActionError(parameter, "Failed to open file.");
        }
    }

    [RelayCommand]
    public void ShowInFolder(object? parameter)
    {
        if (!TryResolveLocalFile(parameter, allowImageDownload: false, out var target, out _) || target == null)
        {
            return;
        }

        try
        {
            _showInFolderAction(target);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.ShowInFolder");
            SetActionError(parameter, "Failed to open folder.");
        }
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
                await CopyFileToDestinationAsync(fileItem.LocalPath, destination, fileItem, "Failed to save file.").ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(fileItem.FileId))
            {
                SetActionError(fileItem, "File is unavailable for download.");
                return;
            }

            if (fileItem.IsDownloading) return;

            var downloadedPath = await DownloadFileCoreAsync(fileItem).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
            {
                await CopyFileToDestinationAsync(downloadedPath, destination, fileItem, "Failed to save file.").ConfigureAwait(false);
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

            if (imageItem.IsDownloaded && !string.IsNullOrWhiteSpace(imageItem.LocalPath) && File.Exists(imageItem.LocalPath))
            {
                await CopyFileToDestinationAsync(imageItem.LocalPath, destination, imageItem, "Failed to save image.").ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(imageItem.FileId))
            {
                if (Downloader == null)
                {
                    SetActionError(imageItem, "Can't download right now. Try again.");
                    return;
                }

                var fullPath = await DownloadImageAsync(imageItem, openWhenDone: false).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
                {
                    await CopyFileToDestinationAsync(fullPath, destination, imageItem, "Failed to save image.").ConfigureAwait(false);
                }
                return;
            }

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
                await CopyFileToDestinationAsync(localPath, destination, imageItem, "Failed to save image.").ConfigureAwait(false);
                return;
            }

            if (imageItem.ThumbnailImage is BitmapSource bmp)
            {
                try
                {
                    var safeBmp = MetroSyncThumbnails.EnsureThreadSafeBitmap(bmp);
                    await Task.Run(() =>
                    {
                        var dir = Path.GetDirectoryName(Path.GetFullPath(destination));
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }

                        var encoder = new JpegBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(safeBmp));
                        using var stream = File.Create(destination);
                        encoder.Save(stream);
                    }, _lifecycleToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "Failed to encode image to save destination");
                    SetActionError(imageItem, "Failed to save image.");
                }
                return;
            }

            SetActionError(imageItem, "No image available to save.");
        }
        else if (parameter is string path)
        {
            if (!File.Exists(path))
            {
                RunOnUIThread(() => ErrorMessage = "File not found.");
                return;
            }

            string defaultName = Path.GetFileName(path);
            var destination = _pickSaveFileAction(defaultName, "All files (*.*)|*.*");
            if (string.IsNullOrWhiteSpace(destination)) return;

            await CopyFileToDestinationAsync(path, destination, null, "Failed to save file.").ConfigureAwait(false);
        }
    }

    private async Task CopyFileToDestinationAsync(string source, string destination, object? item, string errorMessage)
    {
        try
        {
            await Task.Run(() => SafeCopyFile(source, destination), _lifecycleToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "Failed to copy file to save destination");
            SetActionError(item, errorMessage);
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

        if (bitmapToCopy == null)
        {
            SetActionError(parameter, "No image available to copy.");
            return;
        }

        try
        {
            _copyImageAction(bitmapToCopy);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.CopyImage");
            SetActionError(parameter, "Failed to copy image to clipboard.");
        }
    }

    [RelayCommand]
    public void CopyLink(object? parameter)
    {
        string? url = parameter switch
        {
            TextPayloadItem textItem => textItem.FirstUrl ?? ExtractFirstUrl(textItem.Text),
            string str => str,
            Uri uri => uri.AbsoluteUri,
            _ => null
        };

        if (string.IsNullOrEmpty(url))
        {
            RunOnUIThread(() => ErrorMessage = "No link to copy.");
            return;
        }

        try
        {
            _copyTextAction(url);
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "MetroSyncWidgetViewModel.CopyLink");
            RunOnUIThread(() => ErrorMessage = "Failed to copy link to clipboard.");
        }
    }

    [RelayCommand]
    public void DismissError()
    {
        ErrorMessage = null;
    }

    [RelayCommand]
    public async Task ReconnectFromErrorAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        if (!IsDisposed && !IsPaired)
        {
            RunOnUIThread(OpenSetup);
        }
    }

    [RelayCommand]
    public async Task DisconnectAsync()
    {
        try
        {
            CancelAllTracked(_sendCtsMap);
            CancelAllTracked(_downloadCtsMap);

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

                await RunOnUIThreadAsync(() =>
                {
                    if (IsDisposed) return;
                    Items.Clear();
                    IsPaired = false;
                    EngineState = EngineState.Stopped;
                    ErrorMessage = null;
                }, _lifecycleToken).ConfigureAwait(false);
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
                ErrorMessage = FormatUserError(ex);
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

    private void ExecuteClipboardAction(Action clipboardOp, string logContext, string userErrorMessage)
    {
        Action copyAction = () =>
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    clipboardOp();
                    return;
                }
                catch (COMException) when (i < 4)
                {
                    Thread.Sleep(20);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, logContext);
                    if (!IsDisposed) ErrorMessage = userErrorMessage;
                    return;
                }
            }
        };

        RunOnUIThread(copyAction);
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

    private static void DefaultOpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static void DefaultOpenFile(string filePath) =>
        Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });

    private static void DefaultShowInFolder(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{fullPath}\"",
            UseShellExecute = false
        });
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

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0) return;

        if (disposing)
        {
            WidgetMessenger.Default.UnregisterAll(this);
            CancelAllTracked(_sendCtsMap);
            CancelAllTracked(_downloadCtsMap);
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