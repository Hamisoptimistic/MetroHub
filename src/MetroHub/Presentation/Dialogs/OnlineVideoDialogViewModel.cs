using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Represents a preview or saved online video card in <see cref="OnlineVideoDialog"/>.
/// </summary>
public sealed partial class OnlineVideoCardItem : ObservableObject
{
    public OnlineVideoCardItem(
        string url,
        string title,
        string? thumbnailUrl = null,
        string? duration = null,
        string? channel = null,
        bool isLive = false,
        bool isActive = false,
        string? qualityLabel = null)
    {
        Url = url;
        Title = title;
        ThumbnailUrl = thumbnailUrl;
        Duration = duration;
        Channel = channel;
        IsLive = isLive;
        _isActive = isActive;
        QualityLabel = qualityLabel;
    }

    public string Url { get; }
    public string Title { get; }
    public string? ThumbnailUrl { get; }
    public string? Duration { get; }
    public string? Channel { get; }
    public bool IsLive { get; }
    public string? QualityLabel { get; }

    public bool HasDuration => !IsLive && !string.IsNullOrWhiteSpace(Duration);
    public bool HasChannel => !string.IsNullOrWhiteSpace(Channel);
    public bool HasQuality => !string.IsNullOrWhiteSpace(QualityLabel);
    public bool HasThumbnail => Thumbnail is not null;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    private BitmapImage? _thumbnail;

    internal volatile bool IsRemoved;
}

/// <summary>
/// ViewModel for managing, previewing, switching, and removing online video wallpapers.
/// </summary>
public sealed partial class OnlineVideoDialogViewModel : ObservableObject, IDisposable
{
    private const string OnlineVideoResolveErrorText = "Couldn't play that link. Check the URL and try again.";

    private readonly SettingsService _settingsService;
    private readonly Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>> _onlineVideoResolver;
    private readonly Func<string, string?, CancellationToken, Task<BitmapImage?>> _thumbnailLoader;
    private readonly Action<string?> _thumbnailDeleter;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private CancellationTokenSource? _resolveCts;
    private CancellationTokenSource? _previewThumbCts;
    private volatile bool _disposed;

    [ObservableProperty]
    private string _inputUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotResolving))]
    private bool _isResolving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private OnlineVideoCardItem? _preview;

    public ObservableCollection<OnlineVideoCardItem> HistoryItems { get; } = [];

    public bool IsNotResolving => !IsResolving;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasPreview => Preview is not null;
    public bool HasHistory => HistoryItems.Count > 0;

    public OnlineVideoDialogViewModel(SettingsService? settingsService = null)
        : this(settingsService, onlineVideoResolver: null, thumbnailLoader: null, thumbnailDeleter: null)
    {
    }

    internal OnlineVideoDialogViewModel(
        SettingsService? settingsService,
        Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>>? onlineVideoResolver,
        Func<string, string?, CancellationToken, Task<BitmapImage?>>? thumbnailLoader = null,
        Action<string?>? thumbnailDeleter = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        _onlineVideoResolver = onlineVideoResolver ?? OnlineVideoResolver.Instance.ResolveAsync;
        _thumbnailLoader = thumbnailLoader ?? OnlineVideoThumbnailCache.GetOrDownloadAsync;
        _thumbnailDeleter = thumbnailDeleter ?? OnlineVideoThumbnailCache.DeleteCachedThumbnail;

        LoadHistoryFromSettings();
    }

    public async Task SearchAsync()
    {
        if (_disposed) return;

        CancelPendingResolve();
        CancelPreviewThumbnail();
        ClearPreview();
        ErrorText = string.Empty;

        string trimmedUrl = InputUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedUrl))
        {
            IsResolving = false;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        CancellationToken ct = cts.Token;
        _resolveCts = cts;

        int sid = VideoWallpaperLog.NextId();
        IsResolving = true;

        try
        {
            int maxHeight = BackdropCatalog.NormalizeOnlineVideoHeight(_settingsService.Current.OnlineVideoMaxHeight);
            VideoWallpaperLog.Section($"Dialog Search #{sid} (OnlineVideo)");
            VideoWallpaperLog.Info("UI", "Search", $"url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}  maxHeight={maxHeight}");

            OnlineVideoResolution resolved = await _onlineVideoResolver(trimmedUrl, maxHeight, null, ct)
                .ConfigureAwait(true);

            if (ct.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed)
            {
                return;
            }

            string effectiveTitle = string.IsNullOrWhiteSpace(resolved.Title) ? trimmedUrl : resolved.Title.Trim();
            string qualityLabel = FormatQualityBadge(resolved, maxHeight);
            var previewCard = new OnlineVideoCardItem(
                trimmedUrl,
                effectiveTitle,
                resolved.ThumbnailUrl,
                resolved.Duration,
                resolved.Channel,
                resolved.IsLive,
                qualityLabel: qualityLabel);

            Preview = previewCard;
            StartPreviewThumbnailLoad(previewCard);
        }
        catch (OperationCanceledException)
        {
            VideoWallpaperLog.Info("UI", "Cancel", $"Search #{sid} cancelled");
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "OnlineVideoDialogViewModel.Search", "UI", "Failed", $"Search #{sid}  url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_resolveCts, cts) && !_disposed)
            {
                ErrorText = OnlineVideoResolveErrorText;
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _resolveCts, null, cts), cts))
            {
                IsResolving = false;
            }

            cts.Dispose();
        }
    }

    public void AddPreview()
    {
        if (_disposed || Preview is not { } preview) return;

        var current = _settingsService.Current;
        current.OnlineVideoHistory ??= [];

        current.OnlineVideoHistory.RemoveAll(item =>
            string.Equals(item.Url?.Trim(), preview.Url, StringComparison.OrdinalIgnoreCase));

        var newHistoryItem = new OnlineVideoHistoryItem(
            preview.Url,
            preview.Title,
            preview.ThumbnailUrl,
            preview.Duration,
            preview.Channel,
            preview.IsLive);
        current.OnlineVideoHistory.Insert(0, newHistoryItem);

        bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
        current.OnlineVideoUrl = preview.Url;
        current.BackdropType = "OnlineVideo";

        BitmapImage? loadedThumb = preview.Thumbnail;
        CancelPreviewThumbnail();
        ClearPreview();

        RemoveMatchingCard(preview.Url);
        var card = new OnlineVideoCardItem(
            newHistoryItem.Url,
            newHistoryItem.Title,
            newHistoryItem.ThumbnailUrl,
            newHistoryItem.Duration,
            newHistoryItem.Channel,
            newHistoryItem.IsLive,
            isActive: true)
        {
            Thumbnail = loadedThumb
        };
        HistoryItems.Insert(0, card);
        UpdateActiveMarkers(newHistoryItem.Url);
        OnPropertyChanged(nameof(HasHistory));

        if (loadedThumb is null)
        {
            LoadCardThumbnailAsync(card, _lifetimeCts.Token).FireAndForget("OnlineVideoDialogViewModel.LoadAddedCardThumb");
        }

        InputUrl = string.Empty;
        ErrorText = string.Empty;

        VideoWallpaperLog.Info("UI", "Added", $"title=\"{newHistoryItem.Title}\"  backdropChanged={backdropChanged}");

        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.OnlineVideoUrl));
    }

    public void CancelPreviewOrResolve()
    {
        CancelPendingResolve();
        CancelPreviewThumbnail();
        ClearPreview();
        ErrorText = string.Empty;
        IsResolving = false;
    }

    public void SelectCard(OnlineVideoCardItem? card)
    {
        if (_disposed || card is null || string.IsNullOrWhiteSpace(card.Url)) return;

        CancelPendingResolve();
        IsResolving = false;
        ErrorText = string.Empty;

        var current = _settingsService.Current;
        bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
        current.OnlineVideoUrl = card.Url;
        current.BackdropType = "OnlineVideo";
        UpdateActiveMarkers(card.Url);

        VideoWallpaperLog.Section("History Select (OnlineVideo)");
        VideoWallpaperLog.Info("UI", "History", $"url={VideoWallpaperLog.SummarizeUrl(card.Url)}  backdropChanged={backdropChanged}");

        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.OnlineVideoUrl));
    }

    public void RemoveCard(OnlineVideoCardItem? card)
    {
        if (_disposed || card is null) return;

        string cardUrl = card.Url.Trim();
        var current = _settingsService.Current;
        bool wasPlaying = !string.IsNullOrWhiteSpace(current.OnlineVideoUrl) &&
                          string.Equals(current.OnlineVideoUrl.Trim(), cardUrl, StringComparison.OrdinalIgnoreCase);

        current.OnlineVideoHistory?.RemoveAll(item =>
            string.Equals(item.Url?.Trim(), cardUrl, StringComparison.OrdinalIgnoreCase));

        card.IsRemoved = true;
        card.Thumbnail = null;
        HistoryItems.Remove(card);
        OnPropertyChanged(nameof(HasHistory));

        Safe.TryIgnore(() => _thumbnailDeleter(card.Url), "OnlineVideoDialogViewModel.DeleteCachedThumbnail");

        if (wasPlaying)
        {
            current.OnlineVideoUrl = null;
            _settingsService.NotifyChanged(nameof(AppSettings.OnlineVideoUrl));
        }
        else
        {
            _settingsService.Save();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelPendingResolve();
        CancelPreviewThumbnail();
        Safe.TryIgnore(_lifetimeCts.Cancel, "OnlineVideoDialogViewModel.Dispose.Cancel");
        _lifetimeCts.Dispose();

        ClearPreview();

        foreach (OnlineVideoCardItem card in HistoryItems)
        {
            card.IsRemoved = true;
            card.Thumbnail = null;
        }
        HistoryItems.Clear();
    }

    internal static string FormatQualityBadge(OnlineVideoResolution resolved, int maxHeight)
    {
        int height = OnlineVideoResolver.TryParseResolvedHeight(resolved.StreamMeta)
            ?? BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        return height >= 2160
            ? "4K"
            : string.Create(CultureInfo.InvariantCulture, $"{height}p");
    }

    private void LoadHistoryFromSettings()
    {
        var current = _settingsService.Current;
        var items = current.OnlineVideoHistory;
        string? activeUrl = current.OnlineVideoUrl?.Trim();

        HistoryItems.Clear();
        if (items is not null)
        {
            foreach (OnlineVideoHistoryItem item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Url)) continue;
                string title = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;
                bool isActive = !string.IsNullOrWhiteSpace(activeUrl) &&
                                string.Equals(item.Url.Trim(), activeUrl, StringComparison.OrdinalIgnoreCase);
                HistoryItems.Add(new OnlineVideoCardItem(
                    item.Url,
                    title,
                    item.ThumbnailUrl,
                    item.Duration,
                    item.Channel,
                    item.IsLive,
                    isActive));
            }
        }

        OnPropertyChanged(nameof(HasHistory));

        if (HistoryItems.Count > 0)
        {
            LoadHistoryThumbnailsAsync(new List<OnlineVideoCardItem>(HistoryItems), _lifetimeCts.Token)
                .FireAndForget("OnlineVideoDialogViewModel.LoadHistoryThumbnails");
        }
    }

    private async Task LoadHistoryThumbnailsAsync(List<OnlineVideoCardItem> cards, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = new List<Task>(cards.Count);

        foreach (OnlineVideoCardItem card in cards)
        {
            tasks.Add(LoadCardThumbnailWithGateAsync(card, gate, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task LoadCardThumbnailWithGateAsync(OnlineVideoCardItem card, SemaphoreSlim gate, CancellationToken ct)
    {
        bool entered = false;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(true);
            entered = true;
            await LoadCardThumbnailAsync(card, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadHistoryThumbnailCancelled");
        }
        finally
        {
            if (entered)
            {
                gate.Release();
            }
        }
    }

    private async Task LoadCardThumbnailAsync(OnlineVideoCardItem card, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _disposed || card.IsRemoved) return;

        try
        {
            BitmapImage? bmp = await _thumbnailLoader(card.Url, card.ThumbnailUrl, ct).ConfigureAwait(true);
            if (bmp is not null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved)
            {
                card.Thumbnail = bmp;
                if (_disposed || card.IsRemoved)
                {
                    card.Thumbnail = null;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadCardThumbnailCancelled");
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "OnlineVideoDialogViewModel.LoadCardThumbnail");
        }
    }

    private void StartPreviewThumbnailLoad(OnlineVideoCardItem previewCard)
    {
        CancelPreviewThumbnail();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _previewThumbCts = cts;
        LoadPreviewThumbnailAsync(previewCard, cts).FireAndForget("OnlineVideoDialogViewModel.LoadPreviewThumbnail");
    }

    private async Task LoadPreviewThumbnailAsync(OnlineVideoCardItem card, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        try
        {
            BitmapImage? bmp = await _thumbnailLoader(card.Url, card.ThumbnailUrl, ct).ConfigureAwait(true);
            if (bmp is not null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved && ReferenceEquals(Preview, card))
            {
                card.Thumbnail = bmp;
                if (_disposed || card.IsRemoved || !ReferenceEquals(Preview, card))
                {
                    card.Thumbnail = null;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadPreviewThumbnailCancelled");
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "OnlineVideoDialogViewModel.LoadPreviewThumbnail");
        }
        finally
        {
            Interlocked.CompareExchange(ref _previewThumbCts, null, cts);
            cts.Dispose();
        }
    }

    private void RemoveMatchingCard(string url)
    {
        string target = url.Trim();
        for (int i = HistoryItems.Count - 1; i >= 0; i--)
        {
            OnlineVideoCardItem existing = HistoryItems[i];
            if (string.Equals(existing.Url.Trim(), target, StringComparison.OrdinalIgnoreCase))
            {
                existing.IsRemoved = true;
                existing.Thumbnail = null;
                HistoryItems.RemoveAt(i);
            }
        }
    }

    private void UpdateActiveMarkers(string? activeUrl)
    {
        string? target = activeUrl?.Trim();
        foreach (OnlineVideoCardItem item in HistoryItems)
        {
            item.IsActive = !string.IsNullOrWhiteSpace(target) &&
                            string.Equals(item.Url.Trim(), target, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void ClearPreview()
    {
        if (Preview is { } existing)
        {
            existing.IsRemoved = true;
            existing.Thumbnail = null;
            Preview = null;
        }
    }

    private void CancelPendingResolve()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _resolveCts, null);
        if (previous is not null)
        {
            Safe.TryIgnore(previous.Cancel, "OnlineVideoDialogViewModel.CancelPendingResolve");
        }
    }

    private void CancelPreviewThumbnail()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _previewThumbCts, null);
        if (previous is not null)
        {
            Safe.TryIgnore(previous.Cancel, "OnlineVideoDialogViewModel.CancelPreviewThumbnail");
        }
    }
}
