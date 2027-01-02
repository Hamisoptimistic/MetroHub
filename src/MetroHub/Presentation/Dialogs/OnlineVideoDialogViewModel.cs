using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

using MetroHub.Core.Media;
using MetroHub.Presentation.Media;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Represents one selectable video quality tier on the preview card.
/// </summary>
public sealed record PreviewQualityOption(int Height, string Label, string? CodecLabel);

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
        string? qualityLabel = null,
        string? codecLabel = null,
        bool isSearchResult = false,
        string? metaLine = null,
        bool isAudioOnly = false,
        bool isPreview = false,
        IReadOnlyList<PreviewQualityOption>? qualityOptions = null,
        PreviewQualityOption? selectedQualityOption = null,
        long? podcastCollectionId = null,
        bool isContainer = false)
    {
        Url = url;
        Title = title;
        ThumbnailUrl = thumbnailUrl;
        Duration = duration;
        Channel = channel;
        IsLive = isLive;
        _isActive = isActive;
        _qualityLabel = qualityLabel;
        _codecLabel = codecLabel;
        IsSearchResult = isSearchResult;
        MetaLine = metaLine;
        SourceHost = TryGetSourceHost(url);
        IsAudioOnly = isAudioOnly || IsHostMatch(SourceHost, "soundcloud.com") || IsHostMatch(SourceHost, "bandcamp.com") || IsHostMatch(SourceHost, "music.youtube.com");
        IsPodcast = podcastCollectionId is > 0 || OnlineVideoResolver.TryParseApplePodcastsUrl(url, out _, out _);
        IsPreview = isPreview;
        QualityOptions = qualityOptions ?? [];
        _selectedQualityOption = selectedQualityOption;
        PodcastCollectionId = podcastCollectionId;
        IsContainer = isContainer;
    }

    public string Url { get; }
    public string Title { get; }
    public string? ThumbnailUrl { get; }
    public string? Duration { get; }
    public string? Channel { get; }
    public bool IsLive { get; }
    public bool IsSearchResult { get; }
    public string? MetaLine { get; }
    public bool IsAudioOnly { get; }
    public bool IsPodcast { get; }
    public bool IsSquareArt => IsAudioOnly || IsPodcast;
    public bool IsPreview { get; }
    public long? PodcastCollectionId { get; }
    public bool IsContainer { get; }
    public bool IsPodcastShowCard => IsSearchResult && PodcastCollectionId is > 0 && Url.StartsWith("https://podcasts.apple.com/podcast/id", StringComparison.OrdinalIgnoreCase);
    public bool HasPodcastShowLink => IsSearchResult && PodcastCollectionId is > 0 && HasChannel && !IsPodcastShowCard;
    public IReadOnlyList<PreviewQualityOption> QualityOptions { get; }
    public bool HasQualityPicker => QualityOptions.Count > 1;
    public bool ShowStaticQuality => !HasQualityPicker && HasQuality;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuality), nameof(ShowStaticQuality))]
    private string? _qualityLabel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCodec))]
    private string? _codecLabel;

    [ObservableProperty]
    private PreviewQualityOption? _selectedQualityOption;

    partial void OnSelectedQualityOptionChanged(PreviewQualityOption? value)
    {
        if (value is null) return;
        QualityLabel = value.Label;
        CodecLabel = value.CodecLabel;
    }

    public bool HasDuration => !IsLive && !string.IsNullOrWhiteSpace(Duration);
    public bool HasChannel => !string.IsNullOrWhiteSpace(Channel);
    public bool HasMetaLine => !string.IsNullOrWhiteSpace(MetaLine);
    public bool HasQuality => !string.IsNullOrWhiteSpace(QualityLabel);
    public bool HasCodec => !string.IsNullOrWhiteSpace(CodecLabel);
    public bool HasThumbnail => Thumbnail is not null;
    public bool HasSourceIcon => SourceIcon is not null;
    public string? SourceHost { get; }
    public bool HasSourceHost => !string.IsNullOrWhiteSpace(SourceHost);
    public bool IsTwitchCard => IsHostMatch(SourceHost, "twitch.tv");
    public bool IsKickCard => IsHostMatch(SourceHost, "kick.com");
    public bool IsM3u8Card => HasPathExtension(Url, ".m3u8");
    public bool IsMp4Card => HasPathExtension(Url, ".mp4");

    private static bool IsHostMatch(string? host, string domain) =>
        host is not null &&
        (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
         host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    private static bool HasPathExtension(string? url, string extension) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? uri) &&
        uri.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    private BitmapImage? _thumbnail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceIcon))]
    private BitmapImage? _sourceIcon;

    internal static string? TryGetSourceHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host[4..]
            : uri.Host;
    }

    internal volatile bool IsRemoved;
}

/// <summary>
/// Represents one autocomplete suggestion row in <see cref="OnlineVideoDialog"/>.
/// </summary>
public sealed partial class SearchSuggestionItem(string text) : ObservableObject
{
    public string Text { get; } = text;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed record SearchFilterTab(OnlineVideoSearchFilter Filter, string Label);

public enum RecentMediaFilter
{
    All,
    Video,
    Audio,
    Live,
    Podcasts
}

public sealed record RecentFilterTab(RecentMediaFilter Filter, string Label);

/// <summary>
/// ViewModel for managing, previewing, switching, and removing online video wallpapers.
/// </summary>
public sealed partial class OnlineVideoDialogViewModel : ObservableObject, IDisposable
{
    private const string DefaultResolveStatus = "Fetching video info…";
    private const string DefaultSearchError = "Couldn't search YouTube right now. Try again.";
    private const string NoResultsError = "No videos found.";
    internal const int SearchPageSize = 16;
    private static readonly TimeSpan DefaultSuggestDebounce = TimeSpan.FromMilliseconds(200);

    private readonly SettingsService _settingsService;
    private readonly Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>> _onlineVideoResolver;
    private readonly Func<string, string?, CancellationToken, Task<BitmapImage?>> _thumbnailLoader;
    private readonly Func<string, CancellationToken, Task<BitmapImage?>> _faviconLoader;
    private readonly Func<string, OnlineVideoSearchSource, CancellationToken, IAsyncEnumerable<OnlineVideoSearchResult>> _streamSearcher;
    private readonly Func<string, OnlineVideoSearchSource, CancellationToken, Task<OnlineVideoSearchResult?>> _channelLiveChecker;
    private readonly Func<string?, CancellationToken, Task<BitmapImage?>> _searchThumbnailLoader;
    private readonly Func<string, OnlineVideoSearchSource, CancellationToken, Task<IReadOnlyList<string>>> _suggester;
    private readonly Func<long, CancellationToken, Task<IReadOnlyList<OnlineVideoSearchResult>>> _podcastShowLookup;
    private readonly Func<string, CancellationToken, Task<PagedSearchResults>> _browseLookup;
    private readonly Func<string, OnlineVideoSearchSource, OnlineVideoSearchFilter, CancellationToken, Task<PagedSearchResults>>? _pageSearcher;
    private readonly TimeSpan _suggestDebounce;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly List<OnlineVideoSearchResult> _pendingSearchResults = [];
    private sealed record PodcastSearchSnapshot(List<OnlineVideoCardItem> Items, List<OnlineVideoSearchResult> Pending, string? Heading, Func<CancellationToken, Task<PagedSearchResults>>? LoadMore);
    private PodcastSearchSnapshot? _previousSearchSnapshot;
    private Func<CancellationToken, Task<PagedSearchResults>>? _loadMorePage;
    private bool _isFetchingNextPage;
    private string? _lastSearchQuery;
    private OnlineVideoSearchFilter _activeFilter = OnlineVideoSearchFilter.Default;
    private RecentMediaFilter _activeRecentFilter = RecentMediaFilter.All;
    private bool _suppressFilterSearch;
    private bool _suppressRecentFilter;
    private bool _suppressHistoryRefresh;

    private CancellationTokenSource? _resolveCts;
    private CancellationTokenSource? _previewThumbCts;
    private CancellationTokenSource? _searchThumbCts;
    private CancellationTokenSource? _suggestCts;
    private bool _suppressSuggestions;
    private bool _isLoadingMore;
    private int _searchSessionId;
    private volatile bool _disposed;

    [ObservableProperty]
    private string _inputUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotResolving))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewCard))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isResolving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGridHeading))]
    [NotifyPropertyChangedFor(nameof(ShowClearResultsButton))]
    [NotifyPropertyChangedFor(nameof(CanGoBackFromShow))]
    [NotifyPropertyChangedFor(nameof(ShowSearchFilterTabs))]
    [NotifyPropertyChangedFor(nameof(ShowRecentFilterTabs))]
    [NotifyPropertyChangedFor(nameof(ShowClearAllHistoryButton))]
    [NotifyPropertyChangedFor(nameof(ShowRecentGrid))]
    [NotifyPropertyChangedFor(nameof(ShowSearchResultsList))]
    [NotifyPropertyChangedFor(nameof(ShowGridHeadingText))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridHeading))]
    [NotifyPropertyChangedFor(nameof(ShowGridHeading))]
    [NotifyPropertyChangedFor(nameof(ShowClearResultsButton))]
    [NotifyPropertyChangedFor(nameof(CanGoBackFromShow))]
    [NotifyPropertyChangedFor(nameof(ShowSearchFilterTabs))]
    [NotifyPropertyChangedFor(nameof(ShowRecentFilterTabs))]
    [NotifyPropertyChangedFor(nameof(ShowClearAllHistoryButton))]
    [NotifyPropertyChangedFor(nameof(ShowRecentGrid))]
    [NotifyPropertyChangedFor(nameof(ShowSearchResultsList))]
    [NotifyPropertyChangedFor(nameof(ShowGridHeadingText))]
    [NotifyPropertyChangedFor(nameof(ActiveItems))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isShowingSearchResults;

    [ObservableProperty]
    private SearchFilterTab? _selectedSearchFilterTab;

    [ObservableProperty]
    private RecentFilterTab? _selectedRecentFilterTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private string _resolveStatus = DefaultResolveStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewCard))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private OnlineVideoCardItem? _preview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResolvingSourceIcon))]
    private BitmapImage? _resolvingSourceIcon;

    [ObservableProperty]
    private bool _isSuggestionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsYouTubeSource))]
    [NotifyPropertyChangedFor(nameof(IsTwitchSource))]
    [NotifyPropertyChangedFor(nameof(IsKickSource))]
    [NotifyPropertyChangedFor(nameof(IsBilibiliSource))]
    [NotifyPropertyChangedFor(nameof(IsSoundCloudSource))]
    [NotifyPropertyChangedFor(nameof(IsBandcampSource))]
    [NotifyPropertyChangedFor(nameof(IsYouTubeMusicSource))]
    [NotifyPropertyChangedFor(nameof(IsPodcastsSource))]
    [NotifyPropertyChangedFor(nameof(SearchPlaceholder))]
    private OnlineVideoSearchSource _searchSource = OnlineVideoSearchSource.YouTube;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridHeading))]
    private string? _channelHeading;

    [ObservableProperty]
    private bool _isSourceMenuOpen;

    public int SelectedSuggestionIndex { get; private set; } = -1;
    public bool IsYouTubeSource => SearchSource == OnlineVideoSearchSource.YouTube;
    public bool IsTwitchSource => SearchSource == OnlineVideoSearchSource.Twitch;
    public bool IsKickSource => SearchSource == OnlineVideoSearchSource.Kick;
    public bool IsBilibiliSource => SearchSource == OnlineVideoSearchSource.Bilibili;
    public bool IsSoundCloudSource => SearchSource == OnlineVideoSearchSource.SoundCloud;
    public bool IsBandcampSource => SearchSource == OnlineVideoSearchSource.Bandcamp;
    public bool IsYouTubeMusicSource => SearchSource == OnlineVideoSearchSource.YouTubeMusic;
    public bool IsPodcastsSource => SearchSource == OnlineVideoSearchSource.Podcasts;
    public string SearchPlaceholder => SearchSource switch
    {
        OnlineVideoSearchSource.Twitch => "Find a Twitch streamer, or paste any link...",
        OnlineVideoSearchSource.Kick => "Find a Kick streamer, or paste any link...",
        OnlineVideoSearchSource.Bilibili => "Search Bilibili, or paste a link...",
        OnlineVideoSearchSource.SoundCloud => "Search SoundCloud, or paste a link...",
        OnlineVideoSearchSource.Bandcamp => "Search Bandcamp, or paste a link...",
        OnlineVideoSearchSource.YouTubeMusic => "Search YouTube Music, or paste a link...",
        OnlineVideoSearchSource.Podcasts => "Search podcasts, or paste an audio link...",
        _ => "Search YouTube, or paste a link from Twitch, Kick, Bilibili, Rumble, SoundCloud, Bandcamp…"
    };

    public ObservableCollection<OnlineVideoCardItem> HistoryItems { get; } = [];
    public ObservableCollection<OnlineVideoCardItem> FilteredHistoryItems { get; } = [];
    public ObservableCollection<OnlineVideoCardItem> SearchResults { get; } = [];
    public ObservableCollection<SearchSuggestionItem> SearchSuggestions { get; } = [];
    public ObservableCollection<SearchFilterTab> SearchFilterTabs { get; } = [];
    public ObservableCollection<RecentFilterTab> RecentFilterTabs { get; } = [];
    public ObservableCollection<OnlineVideoCardItem> ActiveItems => IsShowingSearchResults ? SearchResults : HistoryItems;

    public bool IsNotResolving => !IsResolving;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasPreview => Preview is not null;
    public bool HasResolvingSourceIcon => ResolvingSourceIcon is not null;
    public bool ShowPreviewCard => IsResolving || HasPreview;
    public string GridHeading => IsShowingSearchResults
        ? (string.IsNullOrWhiteSpace(ChannelHeading) ? "Results" : ChannelHeading)
        : "Recent";
    public bool ShowGridHeading => IsShowingSearchResults || HistoryItems.Count > 0;
    public bool ShowEmptyState => !ShowGridHeading && !IsSearching && !ShowPreviewCard;
    public bool ShowClearResultsButton => IsShowingSearchResults && !IsSearching;
    public bool ShowClearAllHistoryButton => !IsShowingSearchResults && !IsSearching && HistoryItems.Count > 0;
    public bool CanGoBackFromShow => IsShowingSearchResults && !IsSearching && _previousSearchSnapshot is not null;
    public bool ShowSearchFilterTabs => IsShowingSearchResults && !CanGoBackFromShow && SearchFilterTabs.Count > 1;
    public bool ShowRecentFilterTabs => !IsShowingSearchResults && !IsSearching && RecentFilterTabs.Count > 1;
    public bool ShowGridHeadingText => !ShowSearchFilterTabs && !ShowRecentFilterTabs;
    public bool ShowRecentGrid => !IsShowingSearchResults && !IsSearching && FilteredHistoryItems.Count > 0;
    public bool ShowSearchResultsList => IsShowingSearchResults && !IsSearching;

    public OnlineVideoDialogViewModel(SettingsService? settingsService = null)
        : this(settingsService, onlineVideoResolver: null, thumbnailLoader: null, faviconLoader: null)
    {
    }

    internal OnlineVideoDialogViewModel(
        SettingsService? settingsService,
        Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>>? onlineVideoResolver,
        Func<string, string?, CancellationToken, Task<BitmapImage?>>? thumbnailLoader = null,
        Func<string, CancellationToken, Task<BitmapImage?>>? faviconLoader = null,
        Func<string, Action<string>?, CancellationToken, Task<IReadOnlyList<OnlineVideoSearchResult>>>? youtubeSearcher = null,
        Func<string?, CancellationToken, Task<BitmapImage?>>? searchThumbnailLoader = null,
        Func<string, OnlineVideoSearchSource, CancellationToken, Task<IReadOnlyList<string>>>? suggester = null,
        TimeSpan? suggestDebounce = null,
        Func<string, OnlineVideoSearchSource, CancellationToken, IAsyncEnumerable<OnlineVideoSearchResult>>? streamSearcher = null,
        Func<string, OnlineVideoSearchSource, CancellationToken, Task<OnlineVideoSearchResult?>>? channelLiveChecker = null,
        Func<long, CancellationToken, Task<IReadOnlyList<OnlineVideoSearchResult>>>? podcastShowLookup = null,
        Func<string, CancellationToken, Task<IReadOnlyList<OnlineVideoSearchResult>>>? browseLookup = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        _onlineVideoResolver = onlineVideoResolver ?? OnlineVideoResolver.Instance.ResolveAsync;
        _thumbnailLoader = thumbnailLoader ?? OnlineVideoThumbnailCache.GetOrDownloadAsync;
        _faviconLoader = faviconLoader ?? LoadDefaultFaviconAsync;
        _streamSearcher = streamSearcher
            ?? (youtubeSearcher is not null
                ? (q, _, ct) => StreamFromBatchSearchAsync(youtubeSearcher, q, ct)
                : (q, source, ct) => OnlineVideoResolver.Instance.SearchStreamAsync(q, null, source, _activeFilter, ct));
        _channelLiveChecker = channelLiveChecker ?? OnlineVideoResolver.Instance.CheckChannelLiveAsync;
        _searchThumbnailLoader = searchThumbnailLoader ?? OnlineVideoThumbnailCache.GetInMemoryAsync;
        _suggester = suggester ?? ((q, source, ct) => OnlineVideoResolver.GetSuggestionsAsync(q, source, ct));
        _podcastShowLookup = podcastShowLookup ?? OnlineVideoResolver.Instance.LookupPodcastEpisodesAsync;
        _browseLookup = browseLookup is not null
            ? async (url, ct) => new PagedSearchResults(await browseLookup(url, ct).ConfigureAwait(false))
            : OnlineVideoResolver.Instance.LookupBrowsePageAsync;
        _pageSearcher = streamSearcher is null && youtubeSearcher is null
            ? OnlineVideoResolver.Instance.SearchInnerTubePageAsync
            : null;
        _suggestDebounce = suggestDebounce ?? DefaultSuggestDebounce;

        HistoryItems.CollectionChanged += (_, _) =>
        {
            if (_suppressHistoryRefresh) return;
            RebuildRecentFilterTabs();
            OnPropertyChanged(nameof(ShowGridHeading));
            OnPropertyChanged(nameof(ShowClearAllHistoryButton));
            OnPropertyChanged(nameof(ShowEmptyState));
        };
        if (Enum.TryParse(_settingsService.Current.OnlineVideoSearchSource, ignoreCase: true, out OnlineVideoSearchSource savedSource) &&
            Enum.IsDefined(savedSource))
        {
            _searchSource = savedSource;
        }
        RebuildFilterTabs();
        LoadHistoryFromSettings();
    }

    partial void OnSearchSourceChanged(OnlineVideoSearchSource value)
    {
        IsSourceMenuOpen = false;
        ErrorText = string.Empty;
        RebuildFilterTabs();
        if (value != OnlineVideoSearchSource.YouTube)
        {
            CloseSuggestions();
        }
    }

    partial void OnSelectedSearchFilterTabChanged(SearchFilterTab? value)
    {
        if (_suppressFilterSearch || value is null || value.Filter == _activeFilter) return;
        _activeFilter = value.Filter;
        ErrorText = string.Empty;
        if (IsShowingSearchResults && !CanGoBackFromShow && !string.IsNullOrWhiteSpace(_lastSearchQuery))
        {
            SearchQueryAsync(_lastSearchQuery).FireAndForget("OnlineVideoDialogViewModel.SwitchSearchFilter");
        }
    }

    private void RebuildFilterTabs()
    {
        _suppressFilterSearch = true;
        try
        {
            _activeFilter = OnlineVideoSearchFilter.Default;
            SearchFilterTabs.Clear();
            foreach ((OnlineVideoSearchFilter filter, string label) in OnlineVideoResolver.GetSearchFilters(SearchSource))
            {
                SearchFilterTabs.Add(new SearchFilterTab(filter, label));
            }
            SelectedSearchFilterTab = SearchFilterTabs.Count > 0 ? SearchFilterTabs[0] : null;
        }
        finally
        {
            _suppressFilterSearch = false;
        }
        OnPropertyChanged(nameof(ShowSearchFilterTabs));
        OnPropertyChanged(nameof(ShowGridHeadingText));
    }

    partial void OnSelectedRecentFilterTabChanged(RecentFilterTab? value)
    {
        if (_suppressRecentFilter || value is null || value.Filter == _activeRecentFilter) return;
        _activeRecentFilter = value.Filter;
        ApplyRecentFilter();
    }

    private void RebuildRecentFilterTabs()
    {
        bool hasVideo = false, hasAudio = false, hasLive = false, hasPodcast = false;
        foreach (OnlineVideoCardItem item in HistoryItems)
        {
            if (item.IsLive) hasLive = true;
            else if (item.IsPodcast) hasPodcast = true;
            else if (item.IsAudioOnly) hasAudio = true;
            else hasVideo = true;
        }

        var desired = new List<RecentFilterTab> { new(RecentMediaFilter.All, "All") };
        if (hasVideo) desired.Add(new(RecentMediaFilter.Video, "Video"));
        if (hasAudio) desired.Add(new(RecentMediaFilter.Audio, "Audio"));
        if (hasLive) desired.Add(new(RecentMediaFilter.Live, "Live"));
        if (hasPodcast) desired.Add(new(RecentMediaFilter.Podcasts, "Podcasts"));

        if (desired.All(t => t.Filter != _activeRecentFilter))
        {
            _activeRecentFilter = RecentMediaFilter.All;
        }

        _suppressRecentFilter = true;
        try
        {
            bool tabsChanged = RecentFilterTabs.Count != desired.Count ||
                               RecentFilterTabs.Where((t, i) => t.Filter != desired[i].Filter).Any();
            if (tabsChanged)
            {
                RecentFilterTabs.Clear();
                foreach (RecentFilterTab tab in desired) RecentFilterTabs.Add(tab);
            }

            SelectedRecentFilterTab = RecentFilterTabs.FirstOrDefault(t => t.Filter == _activeRecentFilter)
                                      ?? RecentFilterTabs.FirstOrDefault();
        }
        finally
        {
            _suppressRecentFilter = false;
        }

        ApplyRecentFilter();
        OnPropertyChanged(nameof(ShowRecentFilterTabs));
        OnPropertyChanged(nameof(ShowGridHeadingText));
    }

    private void ApplyRecentFilter()
    {
        FilteredHistoryItems.Clear();
        foreach (OnlineVideoCardItem item in HistoryItems)
        {
            if (MatchesRecentFilter(item, _activeRecentFilter))
            {
                FilteredHistoryItems.Add(item);
            }
        }
        OnPropertyChanged(nameof(ShowRecentGrid));
    }

    private static bool MatchesRecentFilter(OnlineVideoCardItem item, RecentMediaFilter filter) => filter switch
    {
        RecentMediaFilter.Live => item.IsLive,
        RecentMediaFilter.Podcasts => !item.IsLive && item.IsPodcast,
        RecentMediaFilter.Audio => !item.IsLive && !item.IsPodcast && item.IsAudioOnly,
        RecentMediaFilter.Video => !item.IsLive && !item.IsPodcast && !item.IsAudioOnly,
        _ => true
    };

    public void SelectSearchSource(OnlineVideoSearchSource source)
    {
        bool changed = SearchSource != source;
        IsSourceMenuOpen = false;
        SearchSource = source;
        _settingsService.Current.OnlineVideoSearchSource = source.ToString();
        _settingsService.Save();

        string trimmed = InputUrl?.Trim() ?? string.Empty;
        if (changed && trimmed.Length > 0 && !OnlineVideoResolver.TryNormalizeInputUrl(trimmed, out _))
        {
            SearchAsync().FireAndForget("OnlineVideoDialogViewModel.AutoReSearch");
        }
    }

    partial void OnInputUrlChanged(string value)
    {
        if (_disposed) return;

        if (!_suppressSuggestions)
        {
            ErrorText = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(value) && (IsShowingSearchResults || IsSearching))
        {
            ClearSearchResults();
        }

        if (_suppressSuggestions || SearchSource is OnlineVideoSearchSource.Bandcamp or OnlineVideoSearchSource.Podcasts)
        {
            return;
        }

        string trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length < 2 || OnlineVideoResolver.TryNormalizeInputUrl(trimmed, out _))
        {
            CloseSuggestions();
            return;
        }

        CancelCts(ref _suggestCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _suggestCts = cts;
        FetchSuggestionsAsync(trimmed, cts).FireAndForget("OnlineVideoDialogViewModel.FetchSuggestions");
    }

    public void CloseSuggestions()
    {
        CancelCts(ref _suggestCts);
        IsSuggestionsOpen = false;
        SelectedSuggestionIndex = -1;
        SearchSuggestions.Clear();
    }

    public void MoveSuggestionSelection(int delta)
    {
        if (!IsSuggestionsOpen || SearchSuggestions.Count == 0)
        {
            return;
        }

        int count = SearchSuggestions.Count;
        int next = SelectedSuggestionIndex < 0
            ? (delta > 0 ? 0 : count - 1)
            : (SelectedSuggestionIndex + delta + count) % count;

        SelectedSuggestionIndex = next;
        for (int i = 0; i < count; i++)
        {
            SearchSuggestions[i].IsSelected = i == next;
        }
    }

    public Task AcceptSuggestionAsync(string? text = null)
    {
        string? chosen = text;
        if (chosen is null && SelectedSuggestionIndex >= 0 && SelectedSuggestionIndex < SearchSuggestions.Count)
        {
            chosen = SearchSuggestions[SelectedSuggestionIndex].Text;
        }

        if (string.IsNullOrWhiteSpace(chosen))
        {
            return SearchAsync();
        }

        _suppressSuggestions = true;
        try
        {
            InputUrl = chosen.Trim();
        }
        finally
        {
            _suppressSuggestions = false;
        }

        CloseSuggestions();
        return SearchAsync();
    }

    private async Task FetchSuggestionsAsync(string query, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        try
        {
            if (_suggestDebounce > TimeSpan.Zero)
            {
                await Task.Delay(_suggestDebounce, ct).ConfigureAwait(true);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_suggestCts, cts) || _disposed)
            {
                return;
            }

            IReadOnlyList<string> suggestions = await _suggester(query, SearchSource, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || !ReferenceEquals(_suggestCts, cts) || _disposed)
            {
                return;
            }

            SelectedSuggestionIndex = -1;
            SearchSuggestions.Clear();
            foreach (string item in suggestions)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    SearchSuggestions.Add(new SearchSuggestionItem(item));
                }
            }

            IsSuggestionsOpen = SearchSuggestions.Count > 0;
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchSuggestionsCancelled");
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchSuggestions");
        }
        finally
        {
            Interlocked.CompareExchange(ref _suggestCts, null, cts);
            cts.Dispose();
        }
    }

    public Task SearchAsync()
    {
        if (_disposed) return Task.CompletedTask;

        CloseSuggestions();
        ErrorText = string.Empty;
        string trimmed = InputUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            CancelCts(ref _resolveCts);
            CancelCts(ref _previewThumbCts);
            ResolvingSourceIcon = null;
            ClearPreview();
            ClearSearchResults();
            IsResolving = false;
            return Task.CompletedTask;
        }

        if (OnlineVideoResolver.TryNormalizeInputUrl(trimmed, out string normalizedUrl))
        {
            if (OnlineVideoResolver.TryParseApplePodcastsUrl(normalizedUrl, out long showId, out long? episodeId))
            {
                return LoadPodcastShowAsync(showId, initialHeading: null, saveBackStack: false, targetEpisodeId: episodeId);
            }

            ClearSearchResults();
            return ResolvePreviewAsync(normalizedUrl, highlightSearchCard: null);
        }

        return SearchQueryAsync(trimmed);
    }

    private async Task ResolvePreviewAsync(string url, OnlineVideoCardItem? highlightSearchCard)
    {
        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        ErrorText = string.Empty;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        CancellationToken ct = cts.Token;
        _resolveCts = cts;

        var thumbCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _previewThumbCts = thumbCts;
        bool handedOffToPreview = false;

        int sid = VideoWallpaperLog.NextId();
        int callerThreadId = Environment.CurrentManagedThreadId;
        SynchronizationContext? callerSyncContext = SynchronizationContext.Current;
        bool isAudioOnly = highlightSearchCard?.IsAudioOnly == true || OnlineVideoResolver.IsAudioOnlySource(null, url);
        string defaultStatus = FormatFetchingStatus(OnlineVideoCardItem.TryGetSourceHost(url), isAudioOnly);
        ResolveStatus = defaultStatus;
        ResolvingSourceIcon = null;
        IsResolving = true;
        ClearPreview();

        if (highlightSearchCard is not null)
        {
            UpdateSearchSelection(highlightSearchCard);
        }

        Task<BitmapImage?> resolvingFaviconTask = FetchResolvingFaviconAsync(url, thumbCts.Token);

        try
        {
            int maxHeight = OnlineMediaEngine.GetEffectiveOnlineVideoHeight(_settingsService.Current, url);

            OnlineVideoResolution resolved = await _onlineVideoResolver(
                    url,
                    maxHeight,
                    status => ReportResolveStatus(cts, status, defaultStatus, callerThreadId, callerSyncContext),
                    ct)
                .ConfigureAwait(true);

            if (ct.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed)
            {
                return;
            }

            string effectiveTitle = resolved.IsDirect && highlightSearchCard is not null && !string.IsNullOrWhiteSpace(highlightSearchCard.Title)
                ? highlightSearchCard.Title
                : (string.IsNullOrWhiteSpace(resolved.Title) ? url : resolved.Title.Trim());
            string? effectiveThumbnail = resolved.ThumbnailUrl ?? (resolved.IsDirect ? highlightSearchCard?.ThumbnailUrl : null);
            string? effectiveDuration = resolved.Duration ?? (resolved.IsDirect ? highlightSearchCard?.Duration : null);
            string? effectiveChannel = resolved.Channel ?? (resolved.IsDirect ? highlightSearchCard?.Channel : null);
            var (qualityOptions, selectedQuality) = BuildPreviewQualityOptions(resolved, maxHeight);
            var previewCard = new OnlineVideoCardItem(
                url,
                effectiveTitle,
                effectiveThumbnail,
                effectiveDuration,
                effectiveChannel,
                resolved.IsLive,
                qualityLabel: selectedQuality?.Label ?? FormatQualityBadge(resolved, maxHeight),
                codecLabel: selectedQuality?.CodecLabel ?? FormatCodecBadge(resolved),
                isAudioOnly: resolved.IsAudioOnly || (resolved.IsDirect && highlightSearchCard?.IsAudioOnly == true),
                isPreview: resolved.IsPreview,
                qualityOptions: qualityOptions,
                selectedQualityOption: selectedQuality)
            {
                SourceIcon = ResolvingSourceIcon
            };

            ResolvingSourceIcon = null;
            Preview = previewCard;
            handedOffToPreview = ReferenceEquals(_previewThumbCts, thumbCts);
            if (handedOffToPreview)
            {
                StartPreviewAssetsLoad(previewCard, thumbCts, resolvingFaviconTask);
            }
        }
        catch (OperationCanceledException)
        {
            VideoWallpaperLog.Info("UI", "Cancel", $"Search #{sid} cancelled");
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "OnlineVideoDialogViewModel.ResolvePreviewAsync", "UI", "Failed", $"Search #{sid}  url={VideoWallpaperLog.SummarizeUrl(url)}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_resolveCts, cts) && !_disposed)
            {
                if (highlightSearchCard is not null)
                {
                    UpdateSearchSelection(null);
                }

                ErrorText = FormatResolveError(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _resolveCts, null, cts), cts))
            {
                IsResolving = false;
            }

            if (!handedOffToPreview)
            {
                ResolvingSourceIcon = null;
                Safe.TryIgnore(thumbCts.Cancel, "OnlineVideoDialogViewModel.CancelUnusedFavicon");
                DisposeCtsAfterTaskAsync(resolvingFaviconTask, thumbCts).FireAndForget("OnlineVideoDialogViewModel.DisposeFaviconCts");
            }

            cts.Dispose();
        }
    }

    private static async IAsyncEnumerable<OnlineVideoSearchResult> StreamFromBatchSearchAsync(
        Func<string, Action<string>?, CancellationToken, Task<IReadOnlyList<OnlineVideoSearchResult>>> batchSearcher,
        string query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        IReadOnlyList<OnlineVideoSearchResult> results = await batchSearcher(query, null, ct).ConfigureAwait(false);
        foreach (OnlineVideoSearchResult item in results)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    private async Task SearchQueryAsync(string query)
    {
        OnlineVideoSearchSource activeSource = SearchSource;
        OnlineVideoSearchFilter activeFilter = _activeFilter;
        bool isChannelSource = OnlineVideoResolver.IsChannelSearchSource(activeSource);
        string normalizedQuery = isChannelSource
            ? OnlineVideoResolver.NormalizeChannelName(query)
            : query;
        if (isChannelSource && normalizedQuery.Length == 0)
        {
            ErrorText = "Enter a valid streamer username.";
            return;
        }
        _lastSearchQuery = normalizedQuery;

        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        CancelCts(ref _searchThumbCts);
        ResolvingSourceIcon = null;
        ClearPreview();
        IsResolving = false;
        ClearSearchCardItems();
        _pendingSearchResults.Clear();
        _loadMorePage = null;
        _isFetchingNextPage = false;
        ResetPodcastShowBackStack();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        CancellationToken ct = cts.Token;
        _resolveCts = cts;

        var searchThumbCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchThumbCts = searchThumbCts;

        bool runLiveCheck = isChannelSource && !(activeSource == OnlineVideoSearchSource.Kick && activeFilter == OnlineVideoSearchFilter.Clips);
        ChannelHeading = isChannelSource ? normalizedQuery : null;
        IsShowingSearchResults = true;
        IsSearching = true;
        bool firstBatchShown = false;
        bool liveCheckHandled = !runLiveCheck;
        string? displayChannelName = isChannelSource ? normalizedQuery : null;
        var firstBatch = new List<OnlineVideoCardItem>(SearchPageSize);
        int sid = VideoWallpaperLog.NextId();
        int searchSession = Interlocked.Increment(ref _searchSessionId);

        Task<OnlineVideoSearchResult?> liveCheckTask = !runLiveCheck
            ? Task.FromResult<OnlineVideoSearchResult?>(null)
            : StartLivePinCheckAsync(normalizedQuery, activeSource, searchSession, live =>
            {
                if (searchSession != Volatile.Read(ref _searchSessionId) || _disposed)
                {
                    return;
                }

                liveCheckHandled = true;
                if (live is not null)
                {
                    displayChannelName = string.IsNullOrWhiteSpace(live.Channel) ? (displayChannelName ?? normalizedQuery) : live.Channel;
                    ChannelHeading = $"{displayChannelName} is live";

                    if (!SearchResults.Any(c => string.Equals(c.Url, live.Url, StringComparison.OrdinalIgnoreCase)))
                    {
                        OnlineVideoCardItem liveCard = CreateSearchCard(live);
                        SearchResults.Insert(0, liveCard);
                        if (!firstBatchShown)
                        {
                            // Keep firstBatchShown false so incoming VODs still fill the 16-card page and get thumbnails.
                            firstBatch.Insert(0, liveCard);
                        }
                        else
                        {
                            LoadSearchThumbnailsAsync([liveCard], searchThumbCts.Token)
                                .FireAndForget("OnlineVideoDialogViewModel.LoadLiveCardThumb");
                        }
                    }
                }
                else
                {
                    ChannelHeading = $"{displayChannelName ?? normalizedQuery} is offline";
                }
            }, searchThumbCts.Token);

        try
        {
            void AddResult(OnlineVideoSearchResult r)
            {
                if (string.IsNullOrWhiteSpace(r.Url)) return;
                if (isChannelSource &&
                    string.Equals(displayChannelName, normalizedQuery, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(r.Channel))
                {
                    displayChannelName = r.Channel;
                    if (liveCheckHandled)
                    {
                        ChannelHeading = ChannelHeading?.EndsWith("is live", StringComparison.Ordinal) == true
                            ? $"{displayChannelName} is live"
                            : $"{displayChannelName} is offline";
                    }
                }

                if (SearchResults.Any(c => string.Equals(c.Url, r.Url, StringComparison.OrdinalIgnoreCase))) return;

                if (!firstBatchShown)
                {
                    OnlineVideoCardItem card = CreateSearchCard(r);
                    SearchResults.Add(card);
                    firstBatch.Add(card);

                    if (firstBatch.Count >= SearchPageSize)
                    {
                        firstBatchShown = true;
                        IsSearching = false;
                        LoadSearchThumbnailsAsync(firstBatch, searchThumbCts.Token)
                            .FireAndForget("OnlineVideoDialogViewModel.LoadSearchThumbnails");
                    }
                }
                else
                {
                    _pendingSearchResults.Add(r);
                }
            }

            if (_pageSearcher is not null && activeSource is OnlineVideoSearchSource.YouTube or OnlineVideoSearchSource.YouTubeMusic)
            {
                PagedSearchResults page = await _pageSearcher(normalizedQuery, activeSource, activeFilter, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed) return;
                _loadMorePage = page.LoadMore;
                foreach (OnlineVideoSearchResult r in page.Items) AddResult(r);
            }
            else
            {
                await foreach (OnlineVideoSearchResult r in _streamSearcher(normalizedQuery, activeSource, ct).ConfigureAwait(true))
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed) return;
                    AddResult(r);
                }
            }

            if (isChannelSource && SearchResults.Count == 0 && !liveCheckTask.IsCompleted)
            {
                await liveCheckTask.ConfigureAwait(true);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed)
            {
                return;
            }

            if (SearchResults.Count == 0)
            {
                if (activeFilter == OnlineVideoSearchFilter.Default)
                {
                    ClearSearchResults();
                }
                else
                {
                    IsSearching = false;
                }
                ErrorText = activeSource switch
                {
                    OnlineVideoSearchSource.YouTube or OnlineVideoSearchSource.Bilibili when activeFilter == OnlineVideoSearchFilter.Live => "No live streams found.",
                    OnlineVideoSearchSource.YouTube when activeFilter == OnlineVideoSearchFilter.Playlists => "No playlists found.",
                    OnlineVideoSearchSource.YouTube when activeFilter == OnlineVideoSearchFilter.Channels => "No channels found.",
                    OnlineVideoSearchSource.YouTube or OnlineVideoSearchSource.Bilibili => NoResultsError,
                    OnlineVideoSearchSource.YouTubeMusic when activeFilter == OnlineVideoSearchFilter.Albums => "No albums found.",
                    OnlineVideoSearchSource.YouTubeMusic when activeFilter == OnlineVideoSearchFilter.Playlists => "No playlists found.",
                    OnlineVideoSearchSource.YouTubeMusic when activeFilter == OnlineVideoSearchFilter.Shows => "No podcasts found.",
                    OnlineVideoSearchSource.SoundCloud when activeFilter == OnlineVideoSearchFilter.Albums => "No albums found.",
                    OnlineVideoSearchSource.SoundCloud when activeFilter == OnlineVideoSearchFilter.Playlists => "No playlists found.",
                    OnlineVideoSearchSource.Bandcamp when activeFilter == OnlineVideoSearchFilter.Albums => "No albums found.",
                    OnlineVideoSearchSource.Bandcamp when activeFilter == OnlineVideoSearchFilter.Artists => "No artists found.",
                    OnlineVideoSearchSource.SoundCloud or OnlineVideoSearchSource.Bandcamp or OnlineVideoSearchSource.YouTubeMusic => "No tracks found.",
                    OnlineVideoSearchSource.Podcasts => activeFilter == OnlineVideoSearchFilter.Shows ? "No podcast shows found." : "No podcast episodes found.",
                    OnlineVideoSearchSource.Kick when activeFilter == OnlineVideoSearchFilter.Clips => "No clips found.",
                    _ => $"No live stream or videos found for \"{normalizedQuery}\"."
                };
                return;
            }

            if (!firstBatchShown)
            {
                firstBatchShown = true;
                IsSearching = false;
                LoadSearchThumbnailsAsync(firstBatch, searchThumbCts.Token)
                    .FireAndForget("OnlineVideoDialogViewModel.LoadSearchThumbnails");
            }
        }
        catch (OperationCanceledException)
        {
            VideoWallpaperLog.Info("UI", "Cancel", $"Search #{sid} cancelled");
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "OnlineVideoDialogViewModel.SearchQueryAsync", "UI", "Failed", $"Search #{sid}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_resolveCts, cts) && !_disposed && !firstBatchShown)
            {
                ClearSearchResults();
                ErrorText = FormatSearchError(ex, activeSource);
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _resolveCts, null, cts), cts))
            {
                IsSearching = false;
            }

            cts.Dispose();
        }
    }

    private async Task<OnlineVideoSearchResult?> StartLivePinCheckAsync(
        string channelName,
        OnlineVideoSearchSource source,
        int searchSession,
        Action<OnlineVideoSearchResult?> onResolved,
        CancellationToken ct)
    {
        try
        {
            OnlineVideoSearchResult? live = await _channelLiveChecker(channelName, source, ct)
                .ConfigureAwait(true);
            if (!ct.IsCancellationRequested && !_disposed && searchSession == Volatile.Read(ref _searchSessionId))
            {
                onResolved(live);
            }

            return live;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.LiveCheck");
            if (!ct.IsCancellationRequested && !_disposed && searchSession == Volatile.Read(ref _searchSessionId))
            {
                onResolved(null);
            }

            return null;
        }
    }

    public int LoadMoreSearchResults()
    {
        if (_disposed || !IsShowingSearchResults || IsSearching || _isLoadingMore)
        {
            return 0;
        }

        CancellationTokenSource? thumbCts = _searchThumbCts;
        if (thumbCts is null || thumbCts.IsCancellationRequested)
        {
            return 0;
        }

        int added = 0;
        if (_pendingSearchResults.Count > 0)
        {
            _isLoadingMore = true;
            try
            {
                int count = Math.Min(SearchPageSize, _pendingSearchResults.Count);
                var batch = new List<OnlineVideoCardItem>(count);
                for (int i = 0; i < count; i++)
                {
                    OnlineVideoCardItem card = CreateSearchCard(_pendingSearchResults[i]);
                    SearchResults.Add(card);
                    batch.Add(card);
                }
                _pendingSearchResults.RemoveRange(0, count);
                added = count;

                LoadSearchThumbnailsAsync(batch, thumbCts.Token)
                    .FireAndForget("OnlineVideoDialogViewModel.LoadMoreSearchThumbnails");
            }
            finally
            {
                _isLoadingMore = false;
            }
        }

        if (_pendingSearchResults.Count < SearchPageSize && _loadMorePage is not null && !_isFetchingNextPage)
        {
            FetchNextPageAsync(thumbCts).FireAndForget("OnlineVideoDialogViewModel.FetchNextPage");
        }
        return added;
    }

    private async Task FetchNextPageAsync(CancellationTokenSource thumbCts)
    {
        Func<CancellationToken, Task<PagedSearchResults>>? loadMore = _loadMorePage;
        if (loadMore is null || _isFetchingNextPage || _disposed) return;

        int session = Volatile.Read(ref _searchSessionId);
        bool revealImmediately = _pendingSearchResults.Count == 0;
        _isFetchingNextPage = true;
        try
        {
            PagedSearchResults next = await loadMore(thumbCts.Token).ConfigureAwait(true);
            if (_disposed || thumbCts.IsCancellationRequested || session != Volatile.Read(ref _searchSessionId)) return;

            int newItems = 0;
            foreach (OnlineVideoSearchResult r in next.Items)
            {
                if (string.IsNullOrWhiteSpace(r.Url)) continue;
                if (SearchResults.Any(c => string.Equals(c.Url, r.Url, StringComparison.OrdinalIgnoreCase)) ||
                    _pendingSearchResults.Any(p => string.Equals(p.Url, r.Url, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _pendingSearchResults.Add(r);
                newItems++;
            }
            _loadMorePage = newItems > 0 ? next.LoadMore : null;
            if (revealImmediately && newItems > 0)
            {
                LoadMoreSearchResults();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchNextPage");
            if (session == Volatile.Read(ref _searchSessionId)) _loadMorePage = null;
        }
        finally
        {
            if (session == Volatile.Read(ref _searchSessionId)) _isFetchingNextPage = false;
        }
    }

    private static OnlineVideoCardItem CreateSearchCard(OnlineVideoSearchResult r, bool allowShowLink = true) =>
        new(
            r.Url,
            string.IsNullOrWhiteSpace(r.Title) ? r.Url : r.Title,
            r.ThumbnailUrl,
            r.Duration,
            r.Channel,
            r.IsLive,
            isSearchResult: true,
            metaLine: FormatMetaLine(r.ViewCount, r.UploadedAgo),
            isAudioOnly: r.IsAudioOnly,
            podcastCollectionId: allowShowLink ? r.PodcastCollectionId : null,
            isContainer: r.IsContainer);

    public Task OpenPodcastShowAsync(OnlineVideoCardItem? card) =>
        _disposed || card?.PodcastCollectionId is not > 0
            ? Task.CompletedTask
            : LoadPodcastShowAsync(card.PodcastCollectionId.Value, card.Channel, saveBackStack: true, targetEpisodeId: null);

    public Task OpenContainerAsync(OnlineVideoCardItem? card) =>
        _disposed || card is null || !card.IsContainer || string.IsNullOrWhiteSpace(card.Url)
            ? Task.CompletedTask
            : LoadContainerAsync(
                card.Title,
                "Collection",
                ct => _browseLookup(card.Url, ct),
                "Couldn't load items for this collection.",
                saveBackStack: true,
                targetEpisodeId: null);

    private Task LoadPodcastShowAsync(long showId, string? initialHeading, bool saveBackStack, long? targetEpisodeId) =>
        LoadContainerAsync(
            initialHeading,
            "Podcast",
            async ct => new PagedSearchResults(await _podcastShowLookup(showId, ct).ConfigureAwait(false)),
            saveBackStack
                ? "Couldn't load episodes for this show."
                : "This Apple Podcasts link is unavailable or subscriber-only.",
            saveBackStack,
            targetEpisodeId);

    private async Task LoadContainerAsync(
        string? initialHeading,
        string fallbackHeading,
        Func<CancellationToken, Task<PagedSearchResults>> fetch,
        string emptyError,
        bool saveBackStack,
        long? targetEpisodeId)
    {
        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        CancelCts(ref _searchThumbCts);
        ResolvingSourceIcon = null;
        ClearPreview();
        ErrorText = string.Empty;

        if (saveBackStack)
        {
            _previousSearchSnapshot ??= new([.. SearchResults], [.. _pendingSearchResults], ChannelHeading, _loadMorePage);
            SearchResults.Clear();
        }
        else
        {
            ResetPodcastShowBackStack();
            ClearSearchCardItems();
        }

        _pendingSearchResults.Clear();
        _loadMorePage = null;
        _isFetchingNextPage = false;
        Interlocked.Increment(ref _searchSessionId);

        if (targetEpisodeId.HasValue)
        {
            IsShowingSearchResults = false;
            IsSearching = false;
            ChannelHeading = null;
            ResolveStatus = "Fetching episode info…";
            IsResolving = true;
        }
        else
        {
            IsResolving = false;
            ChannelHeading = string.IsNullOrWhiteSpace(initialHeading) ? fallbackHeading : initialHeading;
            IsShowingSearchResults = true;
            IsSearching = true;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _resolveCts = cts;
        bool stateFinalized = false;
        OnlineVideoSearchResult? matchedEpisode = null;

        void RestoreOrClear()
        {
            if (saveBackStack)
            {
                GoBackFromPodcastShow();
            }
            else
            {
                IsSearching = false;
                IsShowingSearchResults = false;
                IsResolving = false;
                ChannelHeading = null;
            }
            stateFinalized = true;
        }

        try
        {
            PagedSearchResults page = await fetch(cts.Token).ConfigureAwait(true);
            IReadOnlyList<OnlineVideoSearchResult> episodes = page.Items;
            if (cts.IsCancellationRequested || !ReferenceEquals(_resolveCts, cts) || _disposed) return;

            if (episodes.Count == 0)
            {
                RestoreOrClear();
                ErrorText = emptyError;
                return;
            }
            _loadMorePage = page.LoadMore;

            if (targetEpisodeId.HasValue)
            {
                matchedEpisode = episodes.FirstOrDefault(e => e.PodcastEpisodeId == targetEpisodeId.Value && !string.IsNullOrWhiteSpace(e.Url));
            }

            if (matchedEpisode is not null)
            {
                stateFinalized = true;
                _resolveCts = null;
            }
            else
            {
                IsResolving = false;
                ChannelHeading = string.IsNullOrWhiteSpace(initialHeading)
                    ? (episodes.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Channel))?.Channel ?? fallbackHeading)
                    : initialHeading;
                IsShowingSearchResults = true;
                IsSearching = true;

                var firstBatch = new List<OnlineVideoCardItem>(Math.Min(SearchPageSize, episodes.Count));
                foreach (OnlineVideoSearchResult ep in episodes)
                {
                    if (string.IsNullOrWhiteSpace(ep.Url)) continue;
                    if (firstBatch.Count < SearchPageSize)
                    {
                        OnlineVideoCardItem epCard = CreateSearchCard(ep, allowShowLink: false);
                        SearchResults.Add(epCard);
                        firstBatch.Add(epCard);
                    }
                    else
                    {
                        _pendingSearchResults.Add(ep);
                    }
                }

                if (targetEpisodeId.HasValue)
                {
                    ErrorText = "That episode wasn't in the latest 200 episodes. Showing the latest ones.";
                }

                var thumbCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                _searchThumbCts = thumbCts;
                LoadSearchThumbnailsAsync(firstBatch, thumbCts.Token)
                    .FireAndForget("OnlineVideoDialogViewModel.LoadPodcastShowThumbnails");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_resolveCts, cts) && !_disposed)
            {
                RestoreOrClear();
                ErrorText = FormatResolveError(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _resolveCts, null, cts), cts) && !stateFinalized)
            {
                IsSearching = false;
                IsResolving = false;
            }
            cts.Dispose();
        }

        if (matchedEpisode is not null && !_disposed)
        {
            await ResolvePreviewAsync(matchedEpisode.Url, CreateSearchCard(matchedEpisode, allowShowLink: false)).ConfigureAwait(true);
        }
    }

    public void GoBackFromPodcastShow()
    {
        if (_disposed || _previousSearchSnapshot is not { } snapshot) return;

        CancelCts(ref _resolveCts);
        CancelCts(ref _searchThumbCts);
        Interlocked.Increment(ref _searchSessionId);
        _previousSearchSnapshot = null;

        ClearSearchCardItems();
        _pendingSearchResults.Clear();
        foreach (OnlineVideoCardItem item in snapshot.Items) SearchResults.Add(item);
        _pendingSearchResults.AddRange(snapshot.Pending);
        _loadMorePage = snapshot.LoadMore;
        _isFetchingNextPage = false;
        ChannelHeading = snapshot.Heading;
        ErrorText = string.Empty;

        bool wasSearching = IsSearching;
        bool wasShowing = IsShowingSearchResults;
        IsSearching = false;
        IsShowingSearchResults = true;
        if (!wasSearching && wasShowing)
        {
            OnPropertyChanged(nameof(CanGoBackFromShow));
            OnPropertyChanged(nameof(ShowSearchFilterTabs));
            OnPropertyChanged(nameof(ShowGridHeadingText));
        }

        var missingThumbs = snapshot.Items.Where(c => c.Thumbnail is null && !string.IsNullOrWhiteSpace(c.ThumbnailUrl)).ToList();
        if (missingThumbs.Count > 0 || _loadMorePage is not null)
        {
            var thumbCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _searchThumbCts = thumbCts;
            if (missingThumbs.Count > 0)
            {
                LoadSearchThumbnailsAsync(missingThumbs, thumbCts.Token)
                    .FireAndForget("OnlineVideoDialogViewModel.ReloadSearchThumbnails");
            }
        }
    }

    private void ResetPodcastShowBackStack()
    {
        if (_previousSearchSnapshot is not { } snapshot) return;
        _previousSearchSnapshot = null;
        foreach (OnlineVideoCardItem card in snapshot.Items)
        {
            if (!SearchResults.Contains(card)) ClearCardThumbnail(card);
        }
        OnPropertyChanged(nameof(CanGoBackFromShow));
        OnPropertyChanged(nameof(ShowSearchFilterTabs));
        OnPropertyChanged(nameof(ShowGridHeadingText));
    }

    public void AddPreview()
    {
        if (_disposed || Preview is not { } preview) return;

        var current = _settingsService.Current;
        current.OnlineVideoHistory ??= [];

        string previewKey = GetCanonicalHistoryKey(preview.Url);
        current.OnlineVideoHistory.RemoveAll(item =>
            string.Equals(GetCanonicalHistoryKey(item.Url), previewKey, StringComparison.OrdinalIgnoreCase));

        int? preferredHeight = preview.SelectedQualityOption?.Height;
        var newHistoryItem = new OnlineVideoHistoryItem(
            preview.Url,
            preview.Title,
            preview.ThumbnailUrl,
            preview.Duration,
            preview.Channel,
            preview.IsLive,
            preview.IsAudioOnly,
            preferredHeight);
        current.OnlineVideoHistory.Insert(0, newHistoryItem);

        bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
        current.OnlineVideoUrl = preview.Url;
        current.BackdropType = "OnlineVideo";

        BitmapImage? loadedThumb = preview.Thumbnail;
        BitmapImage? loadedSourceIcon = preview.SourceIcon;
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
            isActive: true,
            isAudioOnly: newHistoryItem.IsAudioOnly)
        {
            Thumbnail = loadedThumb,
            SourceIcon = loadedSourceIcon
        };
        HistoryItems.Insert(0, card);
        UpdateActiveMarkers(newHistoryItem.Url);

        if (loadedThumb is null)
        {
            LoadMissingCardAssetsAsync(card, _lifetimeCts.Token)
                .FireAndForget("OnlineVideoDialogViewModel.LoadAddedCardThumb");
        }

        ClearSearchResults();
        CloseSuggestions();
        _suppressSuggestions = true;
        try
        {
            InputUrl = string.Empty;
        }
        finally
        {
            _suppressSuggestions = false;
        }
        ErrorText = string.Empty;

        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.OnlineVideoUrl));
    }

    public void ClearSearchResults()
    {
        if (IsSearching)
        {
            CancelCts(ref _resolveCts);
            IsSearching = false;
        }

        Interlocked.Increment(ref _searchSessionId);
        CancelCts(ref _searchThumbCts);
        _pendingSearchResults.Clear();
        _loadMorePage = null;
        _isFetchingNextPage = false;
        _lastSearchQuery = null;
        ResetPodcastShowBackStack();
        ClearSearchCardItems();
        ChannelHeading = null;
        ErrorText = string.Empty;
        IsShowingSearchResults = false;
    }

    public void CancelPreviewOrResolve()
    {
        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        ResolvingSourceIcon = null;
        ClearPreview();
        UpdateSearchSelection(null);
        ErrorText = string.Empty;
        ResolveStatus = DefaultResolveStatus;
        IsResolving = false;
    }

    public void SelectCard(OnlineVideoCardItem? card)
    {
        if (_disposed || card is null || string.IsNullOrWhiteSpace(card.Url)) return;

        if (card.IsSearchResult)
        {
            if (card.IsPodcastShowCard)
            {
                OpenPodcastShowAsync(card).FireAndForget("OnlineVideoDialogViewModel.OpenPodcastShow");
                return;
            }
            if (card.IsContainer)
            {
                OpenContainerAsync(card).FireAndForget("OnlineVideoDialogViewModel.OpenContainer");
                return;
            }
            ResolvePreviewAsync(card.Url, card)
                .FireAndForget("OnlineVideoDialogViewModel.PreviewSearchResult");
            return;
        }

        CancelCts(ref _resolveCts);
        ResolvingSourceIcon = null;
        IsResolving = false;
        ErrorText = string.Empty;

        var current = _settingsService.Current;
        bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
        current.OnlineVideoUrl = card.Url;
        current.BackdropType = "OnlineVideo";
        UpdateActiveMarkers(card.Url);

        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.OnlineVideoUrl));
    }

    public void RemoveCard(OnlineVideoCardItem? card)
    {
        if (_disposed || card is null) return;

        string cardKey = GetCanonicalHistoryKey(card.Url);
        var current = _settingsService.Current;
        bool wasPlaying = !string.IsNullOrWhiteSpace(current.OnlineVideoUrl) &&
                          string.Equals(GetCanonicalHistoryKey(current.OnlineVideoUrl), cardKey, StringComparison.OrdinalIgnoreCase);

        current.OnlineVideoHistory?.RemoveAll(item =>
            string.Equals(GetCanonicalHistoryKey(item.Url), cardKey, StringComparison.OrdinalIgnoreCase));

        RemoveMatchingCard(card.Url);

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

    public void ClearAllHistory()
    {
        if (_disposed || HistoryItems.Count == 0) return;

        string? activeKey = string.IsNullOrWhiteSpace(_settingsService.Current.OnlineVideoUrl)
            ? null
            : GetCanonicalHistoryKey(_settingsService.Current.OnlineVideoUrl);
        var urlsToDelete = HistoryItems
            .Select(c => c.Url)
            .Where(url => activeKey is null || !string.Equals(GetCanonicalHistoryKey(url), activeKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (OnlineVideoCardItem card in HistoryItems)
        {
            ClearCardThumbnail(card);
        }

        _activeRecentFilter = RecentMediaFilter.All;
        HistoryItems.Clear();
        _settingsService.Current.OnlineVideoHistory?.Clear();
        _settingsService.Save();

        if (urlsToDelete.Count > 0)
        {
            Task.Run(() =>
            {
                foreach (string url in urlsToDelete)
                {
                    OnlineVideoThumbnailCache.DeleteCachedThumbnail(url);
                }
            }).FireAndForget("OnlineVideoDialogViewModel.DeleteClearedThumbnails");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelCts(ref _resolveCts);
        CancelCts(ref _previewThumbCts);
        CancelCts(ref _searchThumbCts);
        CancelCts(ref _suggestCts);
        Safe.TryIgnore(_lifetimeCts.Cancel, "OnlineVideoDialogViewModel.Dispose.Cancel");
        _lifetimeCts.Dispose();

        ResolvingSourceIcon = null;
        ClearPreview();
        _pendingSearchResults.Clear();
        ResetPodcastShowBackStack();
        ClearSearchCardItems();
        SearchSuggestions.Clear();

        foreach (OnlineVideoCardItem card in HistoryItems)
        {
            ClearCardThumbnail(card);
        }
        HistoryItems.Clear();
    }

    internal static string FormatQualityBadge(OnlineVideoResolution resolved, int maxHeight)
    {
        if (resolved.IsAudioOnly)
        {
            return resolved.IsPreview ? "Preview · 0:30" : string.Empty;
        }

        int height = OnlineVideoResolver.TryParseResolvedHeight(resolved.StreamMeta)
            ?? BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        return BackdropCatalog.FormatOnlineVideoQualityLabel(height);
    }

    internal static string? FormatCodecBadge(OnlineVideoResolution resolved)
    {
        if (resolved.IsAudioOnly)
        {
            string? rawCodec = resolved.AudioCodec;
            string codecLabel = rawCodec is not null && (rawCodec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) || rawCodec.StartsWith("aac", StringComparison.OrdinalIgnoreCase))
                ? "AAC"
                : (rawCodec is not null && rawCodec.StartsWith("opus", StringComparison.OrdinalIgnoreCase)
                    ? "Opus"
                    : (rawCodec is not null && rawCodec.StartsWith("mp3", StringComparison.OrdinalIgnoreCase)
                        ? "MP3"
                        : (resolved.FileExtension?.Trim().TrimStart('.').ToUpperInvariant() ?? "AUDIO")));
            return resolved.AudioBitrateKbps > 0
                ? $"{codecLabel} {Math.Round(resolved.AudioBitrateKbps):N0} kbps"
                : codecLabel;
        }

        string? codecShort = resolved.Qualities?
            .FirstOrDefault(q => string.Equals(q.StreamUrl, resolved.StreamUrl, StringComparison.Ordinal))
            ?.CodecShort;

        return NormalizeCodecLabel(codecShort) ??
               (string.IsNullOrWhiteSpace(resolved.FileExtension)
                   ? null
                   : resolved.FileExtension.Trim().TrimStart('.').ToUpperInvariant());
    }

    internal static (IReadOnlyList<PreviewQualityOption> Options, PreviewQualityOption? Selected) BuildPreviewQualityOptions(
        OnlineVideoResolution resolved,
        int preferredHeight)
    {
        if (resolved.IsAudioOnly || resolved.Qualities is not { Count: > 1 } qualities)
        {
            return ([], null);
        }

        string? fallbackExt = string.IsNullOrWhiteSpace(resolved.FileExtension)
            ? null
            : resolved.FileExtension.Trim().TrimStart('.').ToUpperInvariant();

        var ordered = qualities
            .OrderBy(q => q.Height)
            .Select(q => (
                Quality: q,
                Option: new PreviewQualityOption(
                    q.Height,
                    string.IsNullOrWhiteSpace(q.Label) ? BackdropCatalog.FormatOnlineVideoQualityLabel(q.Height) : q.Label,
                    NormalizeCodecLabel(q.CodecShort) ?? fallbackExt)))
            .ToList();

        var selected = ordered.FirstOrDefault(x => string.Equals(x.Quality.StreamUrl, resolved.StreamUrl, StringComparison.Ordinal)).Option
            ?? ordered.LastOrDefault(x => x.Option.Height <= preferredHeight).Option
            ?? ordered[0].Option;

        return (ordered.Select(x => x.Option).ToList(), selected);
    }

    private static string? NormalizeCodecLabel(string? codecShort) =>
        codecShort?.Trim().ToLowerInvariant() switch
        {
            "av1" => "AV1",
            "hevc" => "HEVC",
            "vp9" => "VP9",
            "h264" => "H.264",
            { Length: > 0 } other => other.ToUpperInvariant(),
            _ => null
        };

    internal static string GetCanonicalHistoryKey(string? url)
    {
        string trimmed = url?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return string.Empty;

        string canonical = OnlineVideoResolver.CanonicalizeInputUrl(trimmed);
        if (!Uri.TryCreate(canonical, UriKind.Absolute, out Uri? uri))
        {
            return canonical;
        }

        if (TryExtractYouTubeVideoId(canonical, uri) is { } ytId)
        {
            return "yt:" + ytId;
        }

        if (OnlineVideoResolver.TryParseApplePodcastsUrl(canonical, out long showId, out long? epId))
        {
            return epId.HasValue ? $"apple:{showId}:{epId.Value}" : $"apple:{showId}";
        }

        string host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return $"{uri.Scheme}://{host}{uri.AbsolutePath.TrimEnd('/')}{StripTrackingQueryParams(uri.Query)}";
    }

    private static string? TryExtractYouTubeVideoId(string canonical, Uri uri)
    {
        if (!OnlineVideoResolver.IsYouTubeUrl(canonical)) return null;

        if (OnlineVideoResolver.TryGetQueryVideoId(uri) is { } queryId)
        {
            return queryId;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length > 0 && OnlineVideoResolver.IsSafeVideoId(segments[0]) ? segments[0] : null;
        }

        return segments.Length >= 2 &&
               (string.Equals(segments[0], "shorts", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segments[0], "live", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segments[0], "embed", StringComparison.OrdinalIgnoreCase)) &&
               OnlineVideoResolver.IsSafeVideoId(segments[1])
            ? segments[1]
            : null;
    }

    private static string StripTrackingQueryParams(string query)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;
        var kept = new List<string>();
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = eq >= 0 ? part[..eq] : part;
            if (key.Equals("t", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("si", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("feature", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("pp", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("index", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            kept.Add(part);
        }
        return kept.Count == 0 ? string.Empty : "?" + string.Join('&', kept);
    }

    private void LoadHistoryFromSettings()
    {
        var current = _settingsService.Current;
        var items = current.OnlineVideoHistory;
        string? activeKey = string.IsNullOrWhiteSpace(current.OnlineVideoUrl)
            ? null
            : GetCanonicalHistoryKey(current.OnlineVideoUrl);

        _suppressHistoryRefresh = true;
        try
        {
            HistoryItems.Clear();
            if (items is not null)
            {
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OnlineVideoHistoryItem item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Url)) continue;
                    string key = GetCanonicalHistoryKey(item.Url);
                    if (!seenKeys.Add(key)) continue;

                    string title = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;
                    bool isActive = activeKey is not null && string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase);
                    HistoryItems.Add(new OnlineVideoCardItem(
                        item.Url,
                        title,
                        item.ThumbnailUrl,
                        item.Duration,
                        item.Channel,
                        item.IsLive,
                        isActive,
                        isAudioOnly: item.IsAudioOnly));
                }
            }
        }
        finally
        {
            _suppressHistoryRefresh = false;
        }

        RebuildRecentFilterTabs();
        OnPropertyChanged(nameof(ShowGridHeading));
        OnPropertyChanged(nameof(ShowClearAllHistoryButton));
        OnPropertyChanged(nameof(ShowEmptyState));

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
                await LoadMissingCardAssetsAsync(card, ct).ConfigureAwait(true);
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

    private async Task LoadMissingCardAssetsAsync(OnlineVideoCardItem card, CancellationToken ct)
    {
        await FetchThumbnailAsync(card, ct).ConfigureAwait(true);
        if (card.Thumbnail is null && card.SourceIcon is null && card.HasSourceHost)
        {
            await FetchCardFaviconAsync(card, ct).ConfigureAwait(true);
        }
    }

    private async Task FetchCardFaviconAsync(OnlineVideoCardItem card, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || _disposed || card.IsRemoved) return;

            BitmapImage? icon = await _faviconLoader(card.Url, ct).ConfigureAwait(true);
            if (icon is not null && card.SourceIcon is null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved)
            {
                card.SourceIcon = icon;
            }
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchCardFaviconCancelled");
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchCardFavicon");
        }
    }

    private void StartPreviewAssetsLoad(
        OnlineVideoCardItem previewCard,
        CancellationTokenSource ownedCts,
        Task<BitmapImage?> inFlightFaviconTask)
    {
        RunPreviewAssetsLoadAsync(previewCard, ownedCts, inFlightFaviconTask)
            .FireAndForget("OnlineVideoDialogViewModel.LoadPreviewAssets");
    }

    private async Task RunPreviewAssetsLoadAsync(
        OnlineVideoCardItem card,
        CancellationTokenSource ownedCts,
        Task<BitmapImage?> inFlightFaviconTask)
    {
        try
        {
            await Task.WhenAll(
                FetchThumbnailAsync(card, ownedCts.Token),
                HandOffFaviconAsync(card, inFlightFaviconTask, ownedCts.Token)).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _previewThumbCts, null, ownedCts);
            ownedCts.Dispose();
        }
    }

    private async Task DisposeCtsAfterTaskAsync(Task task, CancellationTokenSource cts)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _previewThumbCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task<BitmapImage?> FetchResolvingFaviconAsync(string url, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || _disposed || OnlineVideoCardItem.TryGetSourceHost(url) is null)
            {
                return null;
            }

            BitmapImage? icon = await _faviconLoader(url, ct).ConfigureAwait(true);
            if (icon is not null && !ct.IsCancellationRequested && !_disposed && IsResolving && Preview is null)
            {
                ResolvingSourceIcon = icon;
            }

            return icon;
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchResolvingFaviconCancelled");
            return null;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoDialogViewModel.FetchResolvingFavicon");
            return null;
        }
    }

    private async Task HandOffFaviconAsync(
        OnlineVideoCardItem card,
        Task<BitmapImage?> inFlightFaviconTask,
        CancellationToken ct)
    {
        if (card.SourceIcon is not null || ct.IsCancellationRequested || _disposed || card.IsRemoved)
        {
            return;
        }

        BitmapImage? icon = await inFlightFaviconTask.ConfigureAwait(true);
        if (icon is not null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved)
        {
            card.SourceIcon = icon;
        }
    }

    private async Task FetchThumbnailAsync(OnlineVideoCardItem card, CancellationToken ct)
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
    }

    internal static string FormatResolveError(Exception ex) => OnlineVideoResolver.FormatResolveError(ex);

    internal static string? FormatMetaLine(string? viewCount, string? uploadedAgo)
    {
        bool hasViews = !string.IsNullOrWhiteSpace(viewCount);
        bool hasAge = !string.IsNullOrWhiteSpace(uploadedAgo);
        if (hasViews && hasAge) return $"{viewCount} · {uploadedAgo}";
        if (hasViews) return viewCount;
        if (hasAge) return uploadedAgo;
        return null;
    }

    internal static string FormatSearchError(Exception ex, OnlineVideoSearchSource source = OnlineVideoSearchSource.YouTube)
    {
        if (ex.Message.Contains("temporarily limiting", StringComparison.OrdinalIgnoreCase))
        {
            return ex.Message;
        }

        string msg = OnlineVideoResolver.FormatResolveError(ex);
        if (!string.Equals(msg, "Couldn't play that link. Check the URL and try again.", StringComparison.Ordinal))
        {
            return msg;
        }

        return source == OnlineVideoSearchSource.YouTube
            ? DefaultSearchError
            : $"Couldn't load {OnlineVideoResolver.FormatSearchSourceName(source)} right now. Try again.";
    }

    private async Task LoadSearchThumbnailsAsync(List<OnlineVideoCardItem> cards, CancellationToken ct)
    {
        var withThumbs = cards.Where(c => !string.IsNullOrWhiteSpace(c.ThumbnailUrl)).ToList();
        if (withThumbs.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(withThumbs.Select(async card =>
        {
            bool entered = false;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(true);
                entered = true;
                if (ct.IsCancellationRequested || _disposed || card.IsRemoved) return;

                BitmapImage? bmp = await _searchThumbnailLoader(card.ThumbnailUrl, ct).ConfigureAwait(true);
                if (bmp is not null && !ct.IsCancellationRequested && !_disposed && !card.IsRemoved)
                {
                    card.Thumbnail = bmp;
                }
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadSearchThumbnailCancelled");
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "OnlineVideoDialogViewModel.LoadSearchThumbnail");
            }
            finally
            {
                if (entered) gate.Release();
            }
        })).ConfigureAwait(false);
    }

    private void ClearSearchCardItems()
    {
        foreach (OnlineVideoCardItem card in SearchResults)
        {
            ClearCardThumbnail(card);
        }
        SearchResults.Clear();
    }

    private void UpdateSearchSelection(OnlineVideoCardItem? selected)
    {
        foreach (OnlineVideoCardItem item in SearchResults)
        {
            item.IsActive = ReferenceEquals(item, selected);
        }
    }

    private static async Task<BitmapImage?> LoadDefaultFaviconAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string rootUrl = OnlineVideoResolver.IsSoundCloudSource(null, uri.Host)
            ? "https://soundcloud.com/"
            : OnlineVideoResolver.IsBandcampSource(null, uri.Host)
                ? "https://bandcamp.com/"
                : OnlineVideoResolver.IsYouTubeMusicSource(uri.Host)
                    ? "https://music.youtube.com/"
                    : uri.GetLeftPart(UriPartial.Authority) + "/";
        WebFaviconResult result = await WebFaviconService.GetFaviconPathAsync(rootUrl, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.IconPath) || !File.Exists(result.IconPath))
        {
            return null;
        }

        BitmapImage? bmp = await DecodeFaviconAsync(result.IconPath, ct).ConfigureAwait(false);
        if (bmp is not null && bmp.PixelWidth != bmp.PixelHeight)
        {
            // Self-heal once if a prior video-page scrape cached a non-square cover image under this domain.
            Safe.TryIgnore(() => File.Delete(result.IconPath), "OnlineVideoDialogViewModel.DeleteNonSquareFavicon");
            result = await WebFaviconService.GetFaviconPathAsync(rootUrl, ct).ConfigureAwait(false);
            bmp = !string.IsNullOrWhiteSpace(result.IconPath) && File.Exists(result.IconPath)
                ? await DecodeFaviconAsync(result.IconPath, ct).ConfigureAwait(false)
                : null;
        }

        return bmp;
    }

    private static Task<BitmapImage?> DecodeFaviconAsync(string iconPath, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(iconPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = fs;
                bmp.DecodePixelWidth = 48;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return (BitmapImage?)bmp;
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "OnlineVideoDialogViewModel.DecodeFavicon");
                return null;
            }
        }, ct);

    private void RemoveMatchingCard(string url)
    {
        string targetKey = GetCanonicalHistoryKey(url);
        for (int i = HistoryItems.Count - 1; i >= 0; i--)
        {
            OnlineVideoCardItem existing = HistoryItems[i];
            if (string.Equals(GetCanonicalHistoryKey(existing.Url), targetKey, StringComparison.OrdinalIgnoreCase))
            {
                ClearCardThumbnail(existing);
                HistoryItems.RemoveAt(i);
            }
        }
    }

    private void UpdateActiveMarkers(string? activeUrl)
    {
        string? targetKey = string.IsNullOrWhiteSpace(activeUrl) ? null : GetCanonicalHistoryKey(activeUrl);
        foreach (OnlineVideoCardItem item in HistoryItems)
        {
            item.IsActive = targetKey is not null &&
                            string.Equals(GetCanonicalHistoryKey(item.Url), targetKey, StringComparison.OrdinalIgnoreCase);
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
        card.SourceIcon = null;
    }

    internal static string FormatFetchingStatus(string? host, bool isAudioOnly = false)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return isAudioOnly ? "Fetching audio info…" : DefaultResolveStatus;
        }

        if (OnlineVideoResolver.IsSoundCloudSource(null, host))
        {
            return "Fetching audio info from SoundCloud…";
        }

        if (OnlineVideoResolver.IsBandcampSource(null, host))
        {
            return "Fetching audio info from Bandcamp…";
        }

        if (OnlineVideoResolver.IsYouTubeMusicSource(host))
        {
            return "Fetching audio info from YouTube Music…";
        }

        return isAudioOnly
            ? $"Fetching audio info from {host}…"
            : $"Fetching video info from {host}…";
    }

    private void ReportResolveStatus(
        CancellationTokenSource cts,
        string? status,
        string defaultFetchingStatus,
        int callerThreadId,
        SynchronizationContext? callerSyncContext)
    {
        if (string.IsNullOrWhiteSpace(status) || _disposed || !ReferenceEquals(_resolveCts, cts))
        {
            return;
        }

        string trimmed = status.Trim();
        string nextStatus = string.Equals(trimmed, "Loading...", StringComparison.OrdinalIgnoreCase)
            ? defaultFetchingStatus
            : trimmed;

        if (Environment.CurrentManagedThreadId != callerThreadId && callerSyncContext is not null)
        {
            callerSyncContext.Post(_ =>
            {
                if (!_disposed && ReferenceEquals(_resolveCts, cts))
                {
                    ResolveStatus = nextStatus;
                }
            }, null);
            return;
        }

        ResolveStatus = nextStatus;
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
