using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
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
    private readonly CancellationTokenSource _lifetimeCts = new();

    private CancellationTokenSource? _resolveCts;
    private CancellationTokenSource? _previewThumbCts;
    private volatile bool _disposed;

    [ObservableProperty]
    private string _inputUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotResolving))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewCard))]
    private bool _isResolving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewCard))]
    private OnlineVideoCardItem? _preview;

    public ObservableCollection<OnlineVideoCardItem> HistoryItems { get; } = [];

    public bool IsNotResolving => !IsResolving;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasPreview => Preview is not null;
    public bool ShowPreviewCard => IsResolving || HasPreview;

    public OnlineVideoDialogViewModel(SettingsService? settingsService = null)
        : this(settingsService, onlineVideoResolver: null, thumbnailLoader: null)
    {
    }

    internal OnlineVideoDialogViewModel(
        SettingsService? settingsService,
        Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>>? onlineVideoResolver,
        Func<string, string?, CancellationToken, Task<BitmapImage?>>? thumbnailLoader = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        _onlineVideoResolver = onlineVideoResolver ?? OnlineVideoResolver.Instance.ResolveAsync;
        _thumbnailLoader = thumbnailLoader ?? OnlineVideoThumbnailCache.GetOrDownloadAsync;

        LoadHistoryFromSettings();
    }

    public async Task SearchAsync()
    {
        if (_disposed) return;

        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        ErrorText = string.Empty;

        string trimmedUrl = InputUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedUrl))
        {
            ClearPreview();
            IsResolving = false;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        CancellationToken ct = cts.Token;
        _resolveCts = cts;

        int sid = VideoWallpaperLog.NextId();
        IsResolving = true;
        ClearPreview();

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
            var previewCard = new OnlineVideoCardItem(
                trimmedUrl,
                effectiveTitle,
                resolved.ThumbnailUrl,
                resolved.Duration,
                resolved.Channel,
                resolved.IsLive,
                qualityLabel: FormatQualityBadge(resolved, maxHeight));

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
        CancelCts(ref _previewThumbCts);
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

        if (loadedThumb is null)
        {
            FetchThumbnailAsync(card, _lifetimeCts.Token).FireAndForget("OnlineVideoDialogViewModel.LoadAddedCardThumb");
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
        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        ClearPreview();
        ErrorText = string.Empty;
        IsResolving = false;
    }

    public void SelectCard(OnlineVideoCardItem? card)
    {
        if (_disposed || card is null || string.IsNullOrWhiteSpace(card.Url)) return;

        CancelCts(ref _resolveCts);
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

        ClearCardThumbnail(card);
        HistoryItems.Remove(card);

        OnlineVideoThumbnailCache.DeleteCachedThumbnail(card.Url);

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

        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        Safe.TryIgnore(_lifetimeCts.Cancel, "OnlineVideoDialogViewModel.Dispose.Cancel");
        _lifetimeCts.Dispose();

        ClearPreview();

        foreach (OnlineVideoCardItem card in HistoryItems)
        {
            ClearCardThumbnail(card);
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

        if (HistoryItems.Count > 0)
        {
            LoadHistoryThumbnailsAsync(new List<OnlineVideoCardItem>(HistoryItems), _lifetimeCts.Token)
                .FireAndForget("OnlineVideoDialogViewModel.LoadHistoryThumbnails");
        }
    }

    private async Task LoadHistoryThumbnailsAsync(List<OnlineVideoCardItem> cards, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(cards.Select(async card =>
        {
            bool entered = false;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(true);
                entered = true;
                await FetchThumbnailAsync(card, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadHistoryThumbnailCancelled");
            }
            finally
            {
                if (entered) gate.Release();
            }
        })).ConfigureAwait(false);
    }

    private void StartPreviewThumbnailLoad(OnlineVideoCardItem previewCard)
    {
        CancelCts(ref _previewThumbCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _previewThumbCts = cts;
        FetchThumbnailAsync(previewCard, cts.Token, cts).FireAndForget("OnlineVideoDialogViewModel.LoadPreviewThumbnail");
    }

    private async Task FetchThumbnailAsync(OnlineVideoCardItem card, CancellationToken ct, CancellationTokenSource? ownedCts = null)
    {
        try
        {
            if (ct.IsCancellationRequested || _disposed || card.IsRemoved) return;

            BitmapImage? bmp = await _thumbnailLoader(card.Url, card.ThumbnailUrl, ct).ConfigureAwait(true);
            if (bmp is not null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved)
            {
                card.Thumbnail = bmp;
            }
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchThumbnailCancelled");
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "OnlineVideoDialogViewModel.FetchThumbnail");
        }
        finally
        {
            if (ownedCts is not null)
            {
                Interlocked.CompareExchange(ref _previewThumbCts, null, ownedCts);
                ownedCts.Dispose();
            }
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
                ClearCardThumbnail(existing);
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
            ClearCardThumbnail(existing);
            Preview = null;
        }
    }

    private static void ClearCardThumbnail(OnlineVideoCardItem card)
    {
        card.IsRemoved = true;
        card.Thumbnail = null;
    }

    private static void CancelCts(ref CancellationTokenSource? field)
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref field, null);
        if (previous is not null)
        {
            Safe.TryIgnore(previous.Cancel, "OnlineVideoDialogViewModel.CancelCts");
        }
    }
}
