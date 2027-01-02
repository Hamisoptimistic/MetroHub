using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetroHub.Core.Media;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.MetroTube.ViewModels;

public sealed record MetroTubeSourceOption(
    OnlineVideoSearchSource Source,
    string Label,
    string IconKey,
    string Placeholder,
    bool IsAudio = false,
    bool HasSeparatorBefore = false);

public sealed record MetroTubeFilterOption(
    OnlineVideoSearchFilter Filter,
    string Label);

public sealed partial class MetroTubeSuggestionItem(string text) : ObservableObject
{
    public string Text { get; } = text;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class MetroTubeSearchResultItem : ObservableObject
{
    public required string Url { get; init; }
    public required string Title { get; init; }
    public required string SourceName { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string? Channel { get; init; }
    public string? MetaLine { get; init; }
    public string? Duration { get; init; }
    public bool IsLive { get; init; }
    public bool IsSquareArt { get; init; }
    public bool IsContainer { get; init; }
    public long? PodcastCollectionId { get; init; }
    public MetroTubeCollectionKind? CollectionKind { get; init; }

    public bool HasChannel => !string.IsNullOrWhiteSpace(Channel);
    public bool HasMetaLine => !string.IsNullOrWhiteSpace(MetaLine);
    public bool HasDuration => !IsLive && !string.IsNullOrWhiteSpace(Duration);

    public MetroTubeSavedTrack ToSavedTrack() => new(
        Url: Url,
        Title: Title,
        Source: SourceName,
        ThumbnailUrl: ThumbnailUrl,
        Creator: Channel,
        MetaLine: MetaLine,
        Duration: Duration,
        IsLive: IsLive,
        IsSquareArt: IsSquareArt);

    public MetroTubeSavedItem ToSavedContainer() => new(
        Id: Guid.NewGuid().ToString("N")[..12],
        Title: Title,
        Kind: CollectionKind ?? MetroTubeCollectionKind.Playlist,
        Source: SourceName,
        Url: Url,
        ThumbnailUrl: ThumbnailUrl,
        Creator: Channel,
        MetaLine: MetaLine,
        PodcastCollectionId: PodcastCollectionId,
        IsSquareArt: IsSquareArt,
        IsLocal: false);

    [ObservableProperty]
    private BitmapImage? _thumbnail;
}

/// <summary>
/// Focused, wallpaper-free search ViewModel backed directly by OnlineVideoResolver.
/// </summary>
public sealed partial class MetroTubeSearchViewModel : ObservableObject, IDisposable
{
    private const int InitialPageCap = 24;
    private static readonly TimeSpan SuggestDebounce = TimeSpan.FromMilliseconds(200);

    public IReadOnlyList<MetroTubeSourceOption> Sources { get; } =
    [
        new(OnlineVideoSearchSource.YouTube, "youtube", "YouTubeVectorImage", "search youtube or paste a link..."),
        new(OnlineVideoSearchSource.Bilibili, "bilibili", "BilibiliVectorImage", "search bilibili or paste a link..."),
        new(OnlineVideoSearchSource.Twitch, "twitch", "TwitchVectorImage", "find a twitch streamer or paste any link..."),
        new(OnlineVideoSearchSource.Kick, "kick", "KickVectorImage", "find a kick streamer or paste any link..."),
        new(OnlineVideoSearchSource.YouTubeMusic, "youtube music", "YouTubeMusicVectorImage", "search youtube music or paste a link...", IsAudio: true, HasSeparatorBefore: true),
        new(OnlineVideoSearchSource.SoundCloud, "soundcloud", "SoundCloudVectorImage", "search soundcloud or paste a link...", IsAudio: true),
        new(OnlineVideoSearchSource.Bandcamp, "bandcamp", "BandcampVectorImage", "search bandcamp or paste a link...", IsAudio: true),
        new(OnlineVideoSearchSource.Podcasts, "podcasts", "PodcastsVectorImage", "search podcasts or paste an audio link...", IsAudio: true)
    ];

    public ObservableCollection<MetroTubeFilterOption> Filters { get; } = [];
    public ObservableCollection<MetroTubeSuggestionItem> Suggestions { get; } = [];
    public ObservableCollection<MetroTubeSearchResultItem> Results { get; } = [];

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _suggestCts;
    private CancellationTokenSource? _thumbCts;
    private Func<CancellationToken, Task<PagedSearchResults>>? _loadMore;
    private string _lastQuery = string.Empty;
    private int _selectedSuggestionIndex = -1;
    private bool _suppressSuggest;
    private bool _suppressFilterSearch;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuery))]
    private string _query = string.Empty;

    [ObservableProperty]
    private MetroTubeSourceOption _selectedSource;

    [ObservableProperty]
    private MetroTubeFilterOption? _selectedFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowResultsList), nameof(IsBusy))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool _isLoadingMore;

    [ObservableProperty]
    private bool _isSuggestionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus), nameof(ShowEmptyState))]
    private string _statusMessage = string.Empty;

    public bool HasQuery => !string.IsNullOrEmpty(Query);
    public bool IsBusy => IsLoading || IsLoadingMore;
    public bool ShowFilters => Filters.Count > 1;
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool ShowResultsList => !IsLoading && Results.Count > 0;
    public bool ShowEmptyState => !IsLoading && Results.Count == 0 && !HasStatus;

    public MetroTubeSearchViewModel()
    {
        _selectedSource = Sources[0];
        RebuildFilters();
    }

    partial void OnQueryChanged(string value)
    {
        if (_suppressSuggest) return;
        ScheduleSuggestions(value);
    }

    partial void OnSelectedSourceChanged(MetroTubeSourceOption value)
    {
        RebuildFilters();
        CloseSuggestions();
        OnPropertyChanged(nameof(ShowEmptyState));

        if (!string.IsNullOrWhiteSpace(_lastQuery))
        {
            SearchAsync(_lastQuery).FireAndForget("MetroTubeSearchViewModel.SourceChanged");
        }
    }

    partial void OnSelectedFilterChanged(MetroTubeFilterOption? value)
    {
        if (_suppressFilterSearch || value is null || string.IsNullOrWhiteSpace(_lastQuery)) return;
        SearchAsync(_lastQuery).FireAndForget("MetroTubeSearchViewModel.FilterChanged");
    }

    [RelayCommand]
    private Task SubmitAsync()
    {
        if (_selectedSuggestionIndex >= 0 && _selectedSuggestionIndex < Suggestions.Count)
        {
            ApplySuggestion(Suggestions[_selectedSuggestionIndex].Text);
            return Task.CompletedTask;
        }

        return SearchAsync();
    }

    [RelayCommand]
    private void SelectSource(MetroTubeSourceOption? option)
    {
        if (option is null || ReferenceEquals(option, SelectedSource)) return;
        SelectedSource = option;
    }

    [RelayCommand]
    private void ApplySuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        _suppressSuggest = true;
        try
        {
            Query = text;
        }
        finally
        {
            _suppressSuggest = false;
        }

        CloseSuggestions();
        SearchAsync(text).FireAndForget("MetroTubeSearchViewModel.ApplySuggestion");
    }

    [RelayCommand]
    private void Clear()
    {
        _suppressSuggest = true;
        try
        {
            Query = string.Empty;
        }
        finally
        {
            _suppressSuggest = false;
        }

        CancelActiveWork();
        _lastQuery = string.Empty;
        _loadMore = null;
        StatusMessage = string.Empty;
        CloseSuggestions();
        Suggestions.Clear();
        Results.Clear();
        OnPropertyChanged(nameof(ShowResultsList));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    public void MoveSuggestion(int delta)
    {
        if (Suggestions.Count == 0) return;

        if (_selectedSuggestionIndex >= 0 && _selectedSuggestionIndex < Suggestions.Count)
        {
            Suggestions[_selectedSuggestionIndex].IsSelected = false;
        }

        int next = _selectedSuggestionIndex + delta;
        if (next < 0) next = Suggestions.Count - 1;
        else if (next >= Suggestions.Count) next = 0;

        _selectedSuggestionIndex = next;
        Suggestions[next].IsSelected = true;
    }

    public void CloseSuggestions()
    {
        _suggestCts?.Cancel();
        _suggestCts?.Dispose();
        _suggestCts = null;
        _selectedSuggestionIndex = -1;
        IsSuggestionsOpen = false;
    }

    public async Task SearchAsync(string? overrideQuery = null)
    {
        if (_disposed) return;

        string raw = (overrideQuery ?? Query).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        CloseSuggestions();
        CancelActiveWork();

        _lastQuery = raw;
        _loadMore = null;
        StatusMessage = string.Empty;
        Results.Clear();
        OnPropertyChanged(nameof(ShowResultsList));
        OnPropertyChanged(nameof(ShowEmptyState));

        var searchCts = new CancellationTokenSource();
        var thumbCts = new CancellationTokenSource();
        _searchCts = searchCts;
        _thumbCts = thumbCts;
        CancellationToken ct = searchCts.Token;

        OnlineVideoSearchSource source = SelectedSource.Source;
        OnlineVideoSearchFilter filter = SelectedFilter?.Filter ?? OnlineVideoSearchFilter.Default;

        IsLoading = true;
        try
        {
            List<MetroTubeSearchResultItem> added;

            if (source is OnlineVideoSearchSource.YouTube or OnlineVideoSearchSource.YouTubeMusic)
            {
                PagedSearchResults page = await OnlineVideoResolver.Instance
                    .SearchInnerTubePageAsync(raw, source, filter, ct)
                    .ConfigureAwait(true);

                if (ct.IsCancellationRequested || !ReferenceEquals(_searchCts, searchCts)) return;

                _loadMore = page.LoadMore;
                added = AppendResults(page.Items, source, filter);
            }
            else
            {
                var streamed = new List<OnlineVideoSearchResult>(InitialPageCap);
                await foreach (OnlineVideoSearchResult item in OnlineVideoResolver.Instance
                    .SearchStreamAsync(raw, null, source, filter, ct)
                    .ConfigureAwait(true))
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_searchCts, searchCts)) return;
                    if (string.IsNullOrWhiteSpace(item.Url)) continue;
                    streamed.Add(item);
                    if (streamed.Count >= InitialPageCap) break;
                }

                added = AppendResults(streamed, source, filter);
            }

            if (added.Count == 0 && !ct.IsCancellationRequested)
            {
                StatusMessage = $"no results on {SelectedSource.Label}";
            }
            else if (added.Count > 0)
            {
                MetroTubeThumbnails.LoadAsync(added, x => x.ThumbnailUrl, (x, bmp) => x.Thumbnail = bmp, thumbCts.Token)
                    .FireAndForget("MetroTubeSearchViewModel.LoadThumbnails");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_searchCts, searchCts))
            {
                StatusMessage = OnlineVideoResolver.FormatResolveError(ex).ToLowerInvariant();
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, searchCts))
            {
                IsLoading = false;
                OnPropertyChanged(nameof(ShowResultsList));
                OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    public async Task LoadMoreIfNeededAsync()
    {
        if (_disposed || IsLoading || IsLoadingMore || _loadMore is null) return;

        CancellationTokenSource? searchCts = _searchCts;
        CancellationToken ct = searchCts?.Token ?? CancellationToken.None;
        CancellationToken thumbCt = _thumbCts?.Token ?? CancellationToken.None;

        IsLoadingMore = true;
        try
        {
            PagedSearchResults next = await _loadMore(ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || !ReferenceEquals(_searchCts, searchCts)) return;

            _loadMore = next.LoadMore;

            List<MetroTubeSearchResultItem> added = AppendResults(
                next.Items,
                SelectedSource.Source,
                SelectedFilter?.Filter ?? OnlineVideoSearchFilter.Default);

            if (added.Count > 0)
            {
                MetroTubeThumbnails.LoadAsync(added, x => x.ThumbnailUrl, (x, bmp) => x.Thumbnail = bmp, thumbCt)
                    .FireAndForget("MetroTubeSearchViewModel.LoadMoreThumbnails");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MetroTubeSearchViewModel.LoadMoreIfNeededAsync");
        }
        finally
        {
            if (ReferenceEquals(_searchCts, searchCts))
            {
                IsLoadingMore = false;
            }
        }
    }

    private List<MetroTubeSearchResultItem> AppendResults(
        IReadOnlyList<OnlineVideoSearchResult> items,
        OnlineVideoSearchSource source,
        OnlineVideoSearchFilter filter)
    {
        var added = new List<MetroTubeSearchResultItem>(items.Count);
        foreach (OnlineVideoSearchResult item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Url)) continue;
            MetroTubeSearchResultItem card = CreateCard(item, source, filter);
            Results.Add(card);
            added.Add(card);
        }

        return added;
    }

    private void RebuildFilters()
    {
        _suppressFilterSearch = true;
        try
        {
            Filters.Clear();
            foreach ((OnlineVideoSearchFilter filter, string label) in OnlineVideoResolver.GetSearchFilters(SelectedSource.Source))
            {
                Filters.Add(new MetroTubeFilterOption(filter, label.ToLowerInvariant()));
            }

            SelectedFilter = Filters.Count > 0 ? Filters[0] : null;
        }
        finally
        {
            _suppressFilterSearch = false;
        }

        OnPropertyChanged(nameof(ShowFilters));
    }

    private void ScheduleSuggestions(string text)
    {
        _suggestCts?.Cancel();
        _suggestCts?.Dispose();
        _suggestCts = null;

        string trimmed = text.Trim();
        if (trimmed.Length < 2 || Uri.TryCreate(trimmed, UriKind.Absolute, out _))
        {
            Suggestions.Clear();
            CloseSuggestions();
            return;
        }

        var cts = new CancellationTokenSource();
        _suggestCts = cts;
        FetchSuggestionsAsync(trimmed, SelectedSource.Source, cts).FireAndForget("MetroTubeSearchViewModel.Suggestions");
    }

    private async Task FetchSuggestionsAsync(string text, OnlineVideoSearchSource source, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(SuggestDebounce, cts.Token).ConfigureAwait(true);
            IReadOnlyList<string> items = await OnlineVideoResolver.GetSuggestionsAsync(text, source, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_suggestCts, cts)) return;

            Suggestions.Clear();
            _selectedSuggestionIndex = -1;
            foreach (string s in items)
            {
                Suggestions.Add(new MetroTubeSuggestionItem(s));
            }

            IsSuggestionsOpen = Suggestions.Count > 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "MetroTubeSearchViewModel.FetchSuggestionsAsync");
        }
    }

    private static MetroTubeSearchResultItem CreateCard(
        OnlineVideoSearchResult r,
        OnlineVideoSearchSource source,
        OnlineVideoSearchFilter filter)
    {
        bool isSquareArt = r.IsAudioOnly
            || r.PodcastCollectionId is > 0
            || (source is OnlineVideoSearchSource.YouTubeMusic && filter != OnlineVideoSearchFilter.Videos)
            || source is OnlineVideoSearchSource.SoundCloud or OnlineVideoSearchSource.Bandcamp or OnlineVideoSearchSource.Podcasts;

        string? meta = null;
        if (!string.IsNullOrWhiteSpace(r.ViewCount)) meta = r.ViewCount;
        if (!string.IsNullOrWhiteSpace(r.UploadedAgo))
        {
            meta = string.IsNullOrWhiteSpace(meta) ? r.UploadedAgo : $"{meta} · {r.UploadedAgo}";
        }

        bool isContainer = r.IsContainer || r.PodcastCollectionId is > 0 && r.Url.StartsWith("https://podcasts.apple.com/podcast/id", StringComparison.OrdinalIgnoreCase);
        MetroTubeCollectionKind? kind = isContainer
            ? MetroTubeLibraryStore.MapFilterToKind(filter)
                ?? (r.PodcastCollectionId is > 0 ? MetroTubeCollectionKind.Podcast : MetroTubeCollectionKind.Playlist)
            : null;

        return new MetroTubeSearchResultItem
        {
            Url = r.Url,
            Title = string.IsNullOrWhiteSpace(r.Title) ? r.Url : r.Title,
            SourceName = OnlineVideoResolver.FormatSearchSourceName(source).ToLowerInvariant(),
            ThumbnailUrl = r.ThumbnailUrl,
            Channel = r.Channel,
            MetaLine = meta,
            Duration = r.Duration,
            IsLive = r.IsLive,
            IsSquareArt = isSquareArt,
            IsContainer = isContainer,
            PodcastCollectionId = r.PodcastCollectionId,
            CollectionKind = kind
        };
    }

    private void CancelActiveWork()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseSuggestions();
        CancelActiveWork();
    }
}
