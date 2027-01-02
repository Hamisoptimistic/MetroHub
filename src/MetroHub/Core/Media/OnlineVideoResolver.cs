using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Models;
using MetroHub.Presentation.Controllers;

using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

public sealed record ResolvedVideoQuality(
    int Height,
    string Label,
    string StreamUrl,
    bool UsesSplitAudio,
    string? StreamMeta = null,
    IReadOnlyDictionary<string, string>? HttpHeaders = null,
    string? FileExtension = null,
    string? CodecShort = null,
    string? VideoSummary = null,
    bool RequiresLiveSegmentProxy = false,
    double Fps = 0,
    double VideoBitrateKbps = 0,
    string? DynamicRange = null,
    long? FileSizeBytes = null,
    string? MuxedAudioCodec = null);

public sealed record OnlineVideoResolution(
    string StreamUrl,
    string Title,
    bool IsDirect,
    string? StreamMeta = null,
    string? ThumbnailUrl = null,
    string? Duration = null,
    string? Channel = null,
    bool IsLive = false,
    string? AudioStreamUrl = null,
    IReadOnlyList<ResolvedVideoQuality>? Qualities = null,
    IReadOnlyDictionary<string, string>? HttpHeaders = null,
    string? FileExtension = null,
    IReadOnlyDictionary<string, string>? AudioHttpHeaders = null,
    string? AudioFileExtension = null,
    string? AudioMeta = null,
    string? VideoSummary = null,
    bool RequiresLiveSegmentProxy = false,
    string? AudioCodec = null,
    double AudioBitrateKbps = 0,
    long? AudioFileSizeBytes = null,
    bool IsAudioOnly = false,
    bool IsPreview = false);

public enum OnlineVideoSearchSource
{
    YouTube,
    Twitch,
    Kick,
    Bilibili,
    SoundCloud,
    Bandcamp,
    YouTubeMusic,
    Podcasts
}

public enum OnlineVideoSearchFilter
{
    Default,
    Live,
    FourK,
    LongVideos,
    Videos,
    Episodes,
    Shows,
    Clips,
    Playlists,
    Channels,
    Albums,
    Artists
}

public sealed record OnlineVideoSearchResult(
    string Url,
    string Title,
    string? ThumbnailUrl = null,
    string? Duration = null,
    string? Channel = null,
    bool IsLive = false,
    string? ViewCount = null,
    string? UploadedAgo = null,
    bool IsAudioOnly = false,
    long? PodcastCollectionId = null,
    long? PodcastEpisodeId = null,
    bool IsContainer = false);

public sealed record PagedSearchResults(
    IReadOnlyList<OnlineVideoSearchResult> Items,
    Func<CancellationToken, Task<PagedSearchResults>>? LoadMore = null);

public readonly record struct OnlineVideoInfo(
    string Resolution,
    string Codecs,
    string Bitrate,
    string Buffer,
    string Range,
    string Size);

/// <summary>
/// Resolves online video URLs into playable stream URLs using direct media detection or an on-demand,
/// SHA-256 verified yt-dlp helper stored in <see cref="AppPaths.ToolsDir"/>.
/// </summary>
public sealed class OnlineVideoResolver
{
    private const string YtDlpReleaseBaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string YtDlpWinZipName = "yt-dlp_win.zip";
    private const string QuickJsReleaseUrl = "https://github.com/quickjs-ng/quickjs/releases/download/v0.18.0/qjs-windows-x86_64.exe";
    private const string QuickJsExpectedSha256 = "FF03398D74EA6E6BD3A8E58058F7003225ABCAC229D7D57775B7AAAE812A49C7";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan ExpireSafetyBuffer = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxCacheTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SelfUpdateInterval = TimeSpan.FromDays(2);
    private static readonly TimeSpan DefaultResolveDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan BotBlockCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultClientFallbackTtl = TimeSpan.FromHours(2);
    internal const string BotBlockMessage = "YouTube temporarily blocked these requests. Try again in 2 mins.";
    private const string DefaultResolveErrorMessage = "Couldn't play that link. Check the URL and try again.";
    private const string NetworkErrorMessage = "No internet connection. Check your network and try again.";

    private static readonly (string Pattern, string Message)[] ResolveErrorMappings =
    [
        ("not live", "Streamer is not live."),
        ("is offline", "Streamer is not live."),
        ("live event will begin", "This live stream has not started yet."),
        ("premieres in", "This premiere has not started yet."),
        ("private video", "This video is private."),
        ("video unavailable", "This video is unavailable."),
        ("has been removed", "This video has been removed."),
        ("does not exist", "This video does not exist."),
        ("not a bot", BotBlockMessage),
        ("temporarily blocked", BotBlockMessage),
        ("login_required", "This video requires sign-in or is restricted."),
        ("sign in", "This video requires sign-in or is restricted."),
        ("members-only", "This video is for channel members only."),
        ("soundcloud go+", "All tracks in this collection require SoundCloud Go+."),
        ("not available in your country", "This video is blocked in your region."),
        ("geo", "This video is blocked in your region."),
        ("unsupported url", "This link is not supported."),
        ("no playable video stream", "No compatible stream found for this link."),
        ("getaddrinfo failed", NetworkErrorMessage),
        ("failed to resolve", NetworkErrorMessage),
        ("unable to download", NetworkErrorMessage),
        ("network is unreachable", NetworkErrorMessage),
        ("connection reset", NetworkErrorMessage),
        ("connection refused", NetworkErrorMessage),
        ("timed out", "Timed out checking this link. Try again.")
    ];

    public static string FormatResolveError(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex is TimeoutException
            ? "Timed out checking this link. Try again."
            : FormatResolveError(ex.Message);
    }

    public static string FormatResolveError(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            foreach ((string pattern, string friendly) in ResolveErrorMappings)
            {
                if (message.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return friendly;
                }
            }
        }

        return DefaultResolveErrorMessage;
    }
    private static readonly string[] DirectVideoExtensions = [".mp4", ".m3u8", ".webm", ".mkv", ".mov"];
    private static readonly string[] DirectAudioExtensions = [".mp3", ".m4a", ".aac", ".ogg", ".wav"];
    private static readonly HashSet<string> NonMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mhtml", "mpd", "html", "htm", "xhtml", "php", "aspx", "json", "txt",
        "jpg", "jpeg", "png", "webp", "gif", "svg", "vtt", "srt", "ass"
    };
    private static readonly HashSet<string> TopLevelMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "m4v", "webm", "mkv", "mov", "m3u8"
    };
    private static readonly HashSet<string> StrippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailers", "Transfer-Encoding", "Upgrade", "Accept-Encoding", "Content-Length", "Range", "If-Range"
    };

    private static readonly SocketsHttpHandler _downloadHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AutomaticDecompression = DecompressionMethods.All
    };

    private static readonly HttpClient _downloadClient = new(_downloadHandler)
    {
        Timeout = DownloadTimeout
    };

    private static readonly Lazy<OnlineVideoResolver> _instance = new(() => new OnlineVideoResolver());
    public static OnlineVideoResolver Instance => _instance.Value;

    private readonly record struct CacheEntry(ParsedVideoPackage Package, DateTime ExpiresAtUtc);
    private sealed record PersistedCacheEntry(string Url, ParsedVideoPackage Package, DateTime ExpiresAtUtc);

    private static readonly SemaphoreSlim _helperGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _preferDefaultClientUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _cacheFileLock = new();
    private readonly string? _cacheFilePath;
    private readonly TimeSpan _resolveDebounce;
    private readonly Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? _processRunner;
    private readonly Func<Action<string>?, CancellationToken, Task>? _ensureHelper;
    private readonly Func<string?>? _nodePathFinder;
    private string? _cachedNodePath;
    private int _selfUpdateInFlight;
    private int _cacheLoaded;
    private long _youTubeCooldownUntilTicks;

    public OnlineVideoResolver()
        : this(
            processRunner: null,
            ensureHelper: null,
            nodePathFinder: null,
            cacheFilePath: Path.Combine(AppPaths.CacheDir, "online_video_resolve_cache.json"),
            resolveDebounce: DefaultResolveDebounce)
    {
    }

    internal OnlineVideoResolver(
        Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? processRunner = null,
        Func<Action<string>?, CancellationToken, Task>? ensureHelper = null,
        Func<string?>? nodePathFinder = null,
        string? cacheFilePath = null,
        TimeSpan? resolveDebounce = null)
    {
        _processRunner = processRunner;
        _ensureHelper = ensureHelper;
        _nodePathFinder = nodePathFinder;
        _cacheFilePath = cacheFilePath;
        _resolveDebounce = resolveDebounce ?? TimeSpan.Zero;
    }

    public async Task<OnlineVideoResolution> ResolveAsync(
        string url,
        int maxHeight = 1080,
        Action<string>? statusCallback = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int rid = VideoWallpaperLog.NextId();
        if (!TryParseHttpUri(url, out string trimmedUrl, out Uri? uri))
        {
            VideoWallpaperLog.Warn("Resolve", "Invalid", $"url={VideoWallpaperLog.SummarizeUrl(url)}");
            throw new ArgumentException("Enter a valid HTTP or HTTPS video URL.", nameof(url));
        }

        if (TryGetDirectMedia(trimmedUrl, out string directExt, out bool isDirectAudio))
        {
            VideoWallpaperLog.Info("Resolve", "Direct", $"r{rid}  stream={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
            string ext = directExt.TrimStart('.');
            return new OnlineVideoResolution(
                trimmedUrl,
                DeriveDirectTitle(trimmedUrl),
                IsDirect: true,
                Qualities: [],
                FileExtension: ext,
                AudioCodec: isDirectAudio ? ext : null,
                IsAudioOnly: isDirectAudio);
        }

        trimmedUrl = CanonicalizeInputUrl(trimmedUrl);
        if (!TryParseHttpUri(trimmedUrl, out trimmedUrl, out uri))
        {
            throw new ArgumentException("Enter a valid HTTP or HTTPS video URL.", nameof(url));
        }

        int normalizedHeight = BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        EnsureDiskCacheLoaded();
        if (_cache.TryGetValue(trimmedUrl, out CacheEntry cached) && DateTime.UtcNow < cached.ExpiresAtUtc)
        {
            return cached.Package.ToResolution(normalizedHeight);
        }

        _cache.TryRemove(trimmedUrl, out _);
        bool isYouTube = IsYouTubeUrl(trimmedUrl);
        if (isYouTube && DateTime.UtcNow.Ticks < Interlocked.Read(ref _youTubeCooldownUntilTicks))
        {
            VideoWallpaperLog.Warn("Resolve", "Cooldown", $"r{rid}  YouTube bot-check cooldown active");
            throw new InvalidOperationException(BotBlockMessage);
        }

        if (_resolveDebounce > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(_resolveDebounce, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                VideoWallpaperLog.Info("Resolve", "Cancel", $"r{rid}  cancelled during debounce");
                throw;
            }

            if (_cache.TryGetValue(trimmedUrl, out cached) && DateTime.UtcNow < cached.ExpiresAtUtc)
            {
                return cached.Package.ToResolution(normalizedHeight);
            }

            if (isYouTube && DateTime.UtcNow.Ticks < Interlocked.Read(ref _youTubeCooldownUntilTicks))
            {
                VideoWallpaperLog.Warn("Resolve", "Cooldown", $"r{rid}  YouTube bot-check cooldown active");
                throw new InvalidOperationException(BotBlockMessage);
            }
        }

        await (_ensureHelper is not null ? _ensureHelper(statusCallback, ct) : EnsureHelperAsync(statusCallback, ct)).ConfigureAwait(false);
        statusCallback?.Invoke("Loading...");

        var sw = Stopwatch.StartNew();
        bool useDefaultClient = isYouTube && ShouldUseDefaultClient(trimmedUrl);
        bool fellBackToDefault = false;
        bool isYouTubeMusic = IsYouTubeMusicSource(uri!.Host);
        CancellationTokenSource? artCts = null;
        Task<string?>? ytmArtTask = null;
        if (isYouTubeMusic && _processRunner is null && TryGetQueryVideoId(uri) is { } ytmVideoId)
        {
            artCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ytmArtTask = TryFetchYouTubeMusicArtworkUrlAsync(ytmVideoId, artCts.Token);
        }

        ParsedVideoPackage? package = null;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ProcessStartInfo psi = BuildResolveStartInfo(trimmedUrl, useDefaultClient);
                int exitCode;
                string stdout;
                string stderr;
                try
                {
                    (exitCode, stdout, stderr) = _processRunner is not null
                        ? await _processRunner(psi, ct).ConfigureAwait(false)
                        : await RunProcessAsync(psi, ResolveTimeout, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    VideoWallpaperLog.Info("Resolve", "Cancel", $"r{rid}  cancelled after {sw.ElapsedMilliseconds}ms");
                    throw;
                }
                catch (Exception ex)
                {
                    VideoWallpaperLog.Error(ex, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  yt-dlp execution failed after {sw.ElapsedMilliseconds}ms");
                    throw;
                }

                bool canFallback = isYouTube && !useDefaultClient;
                if (exitCode != 0)
                {
                    string stderrSummary = string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr.Trim();
                    if (isYouTube && IsBotCheckError(stderr))
                    {
                        VideoWallpaperLog.Error(null, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  yt-dlp exit={exitCode}  {sw.ElapsedMilliseconds}ms", $"stderr={stderrSummary}");
                        Interlocked.Exchange(ref _youTubeCooldownUntilTicks, DateTime.UtcNow.Add(BotBlockCooldown).Ticks);
                        throw new InvalidOperationException(BotBlockMessage);
                    }

                    if (canFallback && ShouldRetryWithDefaultClient(stderr))
                    {
                        VideoWallpaperLog.Warn("Resolve", "Fallback", $"r{rid}  visionos exit={exitCode} ({sw.ElapsedMilliseconds}ms); retrying with default client + JS runtime");
                        useDefaultClient = fellBackToDefault = true;
                        continue;
                    }

                    VideoWallpaperLog.Error(null, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  yt-dlp exit={exitCode}  {sw.ElapsedMilliseconds}ms", $"stderr={stderrSummary}");
                    string detail = FirstNonEmptyLine(stderr);
                    throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                        ? $"Video resolution failed (exit code {exitCode.ToString(CultureInfo.InvariantCulture)})."
                        : detail);
                }

                HardwareVideoCapabilities caps = HardwareVideoCapabilities.GetEffectiveCurrent();
                package = ParseYtDlpPackage(stdout, uri.Host, caps, forceAudioOnly: isYouTubeMusic);
                if (package is null)
                {
                    if (canFallback)
                    {
                        VideoWallpaperLog.Warn("Resolve", "Fallback", $"r{rid}  visionos returned no playable stream; retrying with default client");
                        useDefaultClient = fellBackToDefault = true;
                        continue;
                    }

                    VideoWallpaperLog.Error(null, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  parse failed  exit={exitCode}  {sw.ElapsedMilliseconds}ms", $"stdout={stdout.Trim()}", $"stderr={stderr.Trim()}");
                    throw new InvalidOperationException("No playable video stream was found for this URL.");
                }

                if (fellBackToDefault)
                {
                    PreferDefaultClientFallback(trimmedUrl);
                }

                break;
            }

            if (package is null)
            {
                throw new InvalidOperationException("No playable video stream was found for this URL.");
            }

            if (ytmArtTask is not null && package.IsAudioOnly &&
                await ytmArtTask.ConfigureAwait(false) is { } squareArt)
            {
                package = package with { ThumbnailUrl = squareArt };
            }
        }
        finally
        {
            if (artCts is not null)
            {
                artCts.Cancel();
                if (ytmArtTask is { IsCompleted: false })
                {
                    await ytmArtTask.ConfigureAwait(false);
                }
                artCts.Dispose();
            }
        }

        OnlineVideoResolution resolved = package.ToResolution(normalizedHeight);
        if (ComputeCacheExpiryUtc(package, DateTime.UtcNow) is { } expiresAtUtc)
        {
            _cache[trimmedUrl] = new CacheEntry(package, expiresAtUtc);
            SaveDiskCache();
        }
        return resolved;
    }

    private const int SoundCloudApiLimit = 100;
    internal const int SearchStreamFetchCount = 80;
    internal const int MaxSuggestions = 6;
    private static readonly TimeSpan SearchStreamTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SoundCloudApiTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChannelLiveCheckTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SuggestTimeout = TimeSpan.FromSeconds(3);
    private const string YouTubeLiveSearchParams = "EgJAAQ%3D%3D";
    private const string YouTubeFourKSearchParams = "EgJwAQ%3D%3D";
    private const string YouTubeLongSearchParams = "EgIYAg%3D%3D";
    private const string YouTubePlaylistsSearchParams = "EgIQAw%3D%3D";
    private const string YouTubeChannelsSearchParams = "EgIQAg%3D%3D";
    private const string YouTubeChannelVideosTabParams = "EgZ2aWRlb3PyBgQKAjoA";
    private const string YouTubeMusicSongsParams = "EgWKAQIIAWoKEAkQChADEAQQBQ%3D%3D";
    private const string YouTubeMusicVideosParams = "EgWKAQIQAWoKEAkQChADEAQQBQ%3D%3D";
    private const string YouTubeMusicAlbumsParams = "EgWKAQIYAWoKEAkQChADEAQQBQ%3D%3D";
    private const string YouTubeMusicPlaylistsParams = "EgeKAQQoAEABagoQAxAEEAoQCRAF";
    private const string YouTubeMusicEpisodesParams = "EgWKAQJIAWoKEAkQChADEAQQBQ%3D%3D";
    private const string YouTubeMusicPodcastsParams = "EgWKAQJQAWoKEAkQChADEAQQBQ%3D%3D";
    private const int PodcastSearchLimit = 32;
    private const int PodcastShowLookupLimit = 200;
    private static readonly TimeSpan PodcastSearchCacheTtl = TimeSpan.FromMinutes(15);
    private const int PodcastSearchCacheMaxEntries = 32;
    private static readonly ConcurrentDictionary<string, (IReadOnlyList<OnlineVideoSearchResult> Results, DateTime ExpiresAtUtc)> _podcastSearchCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex GoogleThumbSizeRegex = new(@"=w\d+-h\d+", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex ApplePodcastIdRegex = new(@"/podcast/(?:[^/]+/)?id(?<id>\d+)(?:/|$)", RegexOptions.Compiled | RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase);
    private static readonly Regex DurationTextRegex = new(@"^\d{1,2}:\d{2}(?::\d{2})?$", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex SoundCloudAssetRegex = new(@"https://a-v2\.sndcdn\.com/assets/[^""'\s]+\.js", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex SoundCloudClientIdRegex = new(@"client_id\s*:\s*""(?<id>[a-zA-Z0-9]{32})""", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex BandcampTralbumRegex = new(@"data-tralbum=""(?<json>[^""]+)""", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex BandcampClientItemsRegex = new(@"data-client-items=""(?<json>[^""]+)""", RegexOptions.Compiled | RegexOptions.ExplicitCapture);
    private static readonly Regex BandcampGridItemRegex = new(@"<li[^>]*class=""[^""]*music-grid-item[^""]*""[^>]*>(?:(?!</li>).)*?<a\s+href=""(?<href>/(?:album|track)/[^""]+)""(?:(?!</li>).)*?(?:data-original|src)=""(?<img>https?://[^""]*bcbits\.com[^""]+)""(?:(?!</li>).)*?<p\s+class=""title""[^>]*>\s*(?<title>[^<]+)", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.ExplicitCapture);
    private static string? _soundCloudClientId;
    private const string DefaultSearchErrorMessage = "Couldn't search YouTube right now. Try again.";

    private const string TwitchWebClientId = "kimne78kx3ncx6brgo4mv6wki5h1ko";
    private const string TwitchSuggestQuery = "query SearchSuggestions($queryFragment: String!) { searchSuggestions(queryFragment: $queryFragment) { edges { node { text } } } }";
    internal const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    public static async Task<IReadOnlyList<string>> GetSuggestionsAsync(
        string? query,
        OnlineVideoSearchSource source,
        CancellationToken ct = default)
    {
        if (source is OnlineVideoSearchSource.Bandcamp or OnlineVideoSearchSource.Podcasts)
        {
            return [];
        }

        string sanitized = SanitizeSearchQuery(query);
        if (sanitized.Length < 2 || TryNormalizeInputUrl(sanitized, out _))
        {
            return [];
        }

        try
        {
            switch (source)
            {
                case OnlineVideoSearchSource.YouTube:
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={Uri.EscapeDataString(sanitized)}");
                    return ParseSuggestionsJson(await SendSuggestRequestAsync(request, ct).ConfigureAwait(false), MaxSuggestions);
                }
                case OnlineVideoSearchSource.YouTubeMusic:
                {
                    string? json = await PostInnerTubeAsync(
                        "music.youtube.com",
                        "WEB_REMIX",
                        "1.20240925.01.00",
                        "music/get_search_suggestions",
                        w => w.WriteString("input", sanitized),
                        ct,
                        region: "US",
                        timeout: SuggestTimeout).ConfigureAwait(false);
                    return ParseYouTubeMusicSuggestionsJson(json, MaxSuggestions);
                }
                case OnlineVideoSearchSource.SoundCloud:
                {
                    string? json = await SendSoundCloudGetAsync(
                        $"search/queries?q={Uri.EscapeDataString(sanitized)}&limit={MaxSuggestions}",
                        SuggestTimeout,
                        throwOnError: false,
                        ct).ConfigureAwait(false);
                    return ParseSoundCloudSuggestionsJson(json, MaxSuggestions);
                }
                case OnlineVideoSearchSource.Twitch:
                {
                    using var ms = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(ms))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("operationName", "SearchSuggestions");
                        writer.WriteStartObject("variables");
                        writer.WriteString("queryFragment", sanitized);
                        writer.WriteEndObject();
                        writer.WriteString("query", TwitchSuggestQuery);
                        writer.WriteEndObject();
                    }
                    using var request = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql")
                    {
                        Content = new ByteArrayContent(ms.ToArray())
                    };
                    request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
                    request.Headers.TryAddWithoutValidation("Client-ID", TwitchWebClientId);
                    return ParseTwitchSuggestionsJson(await SendSuggestRequestAsync(request, ct).ConfigureAwait(false), MaxSuggestions);
                }
                case OnlineVideoSearchSource.Bilibili:
                    return await BilibiliSearchClient.GetSuggestionsAsync(sanitized, MaxSuggestions, ct).ConfigureAwait(false);
                case OnlineVideoSearchSource.Kick:
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://kick.com/api/search?searched_word={Uri.EscapeDataString(sanitized)}");
                    request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                    return ParseKickSuggestionsJson(await SendSuggestRequestAsync(request, ct).ConfigureAwait(false), MaxSuggestions);
                }
                default:
                    return [];
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoResolver.GetSuggestionsAsync");
            return [];
        }
    }

    internal static async Task<string?> SendSuggestRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SuggestTimeout);
        using HttpResponseMessage response = await HttpHelper.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false)
            : null;
    }

    internal static IReadOnlyList<string> ParseSuggestionsJson(string? json, int maxResults = MaxSuggestions) =>
        ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2 || root[1].ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement el in root[1].EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String) AddSuggestion(results, seen, el.GetString(), max);
                if (results.Count >= max) break;
            }
        });

    internal static IReadOnlyList<string> ParseYouTubeMusicSuggestionsJson(string? json, int maxResults = MaxSuggestions) =>
        ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            foreach (JsonElement r in EnumeratePropertyObjects(root, "searchSuggestionRenderer"))
            {
                if (r.TryGetProperty("suggestion", out JsonElement s)) AddSuggestion(results, seen, GetInnerTubeText(s), max);
                if (results.Count >= max) break;
            }
        });

    internal static IReadOnlyList<string> ParseSoundCloudSuggestionsJson(string? json, int maxResults = MaxSuggestions) =>
        ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("collection", out JsonElement col) || col.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in col.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) AddSuggestion(results, seen, GetJsonString(item, "output") ?? GetJsonString(item, "query"), max);
                if (results.Count >= max) break;
            }
        });

    internal static IReadOnlyList<string> ParseTwitchSuggestionsJson(string? json, int maxResults = MaxSuggestions) =>
        ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("searchSuggestions", out JsonElement ss) || ss.ValueKind != JsonValueKind.Object ||
                !ss.TryGetProperty("edges", out JsonElement edges) || edges.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (JsonElement edge in edges.EnumerateArray())
            {
                if (edge.ValueKind == JsonValueKind.Object && edge.TryGetProperty("node", out JsonElement node) && node.ValueKind == JsonValueKind.Object)
                {
                    AddSuggestion(results, seen, GetJsonString(node, "text"), max);
                }
                if (results.Count >= max) break;
            }
        });

    internal static IReadOnlyList<string> ParseKickSuggestionsJson(string? json, int maxResults = MaxSuggestions) =>
        ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("channels", out JsonElement channels) || channels.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement ch in channels.EnumerateArray())
            {
                if (ch.ValueKind == JsonValueKind.Object) AddSuggestion(results, seen, GetJsonString(ch, "slug"), max);
                if (results.Count >= max) break;
            }
        });

    internal static List<string> ParseSuggestionsCore(
        string? json,
        int maxResults,
        Action<JsonElement, List<string>, HashSet<string>, int> fill)
    {
        if (string.IsNullOrWhiteSpace(json) || maxResults <= 0) return [];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return []; }

        using (doc)
        {
            var results = new List<string>(maxResults);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            fill(doc.RootElement, results, seen, maxResults);
            return results;
        }
    }

    internal static void AddSuggestion(List<string> results, HashSet<string> seen, string? raw, int maxResults)
    {
        if (results.Count >= maxResults || string.IsNullOrWhiteSpace(raw)) return;
        string cleaned = SanitizeTitle(raw);
        if (cleaned.Length > 0 && seen.Add(cleaned)) results.Add(cleaned);
    }

    public async IAsyncEnumerable<OnlineVideoSearchResult> SearchStreamAsync(
        string query,
        Action<string>? statusCallback = null,
        OnlineVideoSearchSource source = OnlineVideoSearchSource.YouTube,
        OnlineVideoSearchFilter filter = OnlineVideoSearchFilter.Default,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string trimmedQuery = IsKeywordSearchSource(source)
            ? SanitizeSearchQuery(query)
            : NormalizeChannelName(query);
        if (trimmedQuery.Length == 0)
        {
            yield break;
        }

        int rid = VideoWallpaperLog.NextId();
        string sourceName = FormatSearchSourceName(source);
        if (source is OnlineVideoSearchSource.YouTube or OnlineVideoSearchSource.YouTubeMusic)
        {
            statusCallback?.Invoke($"Searching {sourceName}…");
            var itSw = Stopwatch.StartNew();
            int itCount = 0;
            PagedSearchResults page = await SearchInnerTubePageAsync(trimmedQuery, source, filter, ct).ConfigureAwait(false);
            while (itCount < SearchStreamFetchCount)
            {
                foreach (OnlineVideoSearchResult item in page.Items)
                {
                    yield return item;
                    if (++itCount >= SearchStreamFetchCount) break;
                }
                if (source != OnlineVideoSearchSource.YouTube || itCount >= SearchStreamFetchCount || page.LoadMore is null) break;
                try { page = await page.LoadMore(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { break; }
            }
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  {sourceName} innertube filter={filter} results={itCount}  {itSw.ElapsedMilliseconds}ms");
            yield break;
        }
        if (source == OnlineVideoSearchSource.Bilibili)
        {
            statusCallback?.Invoke($"Searching {sourceName}…");
            var biliSw = Stopwatch.StartNew();
            int biliCount = 0;
            await foreach (OnlineVideoSearchResult video in BilibiliSearchClient.SearchStreamAsync(trimmedQuery, SearchStreamFetchCount, filter == OnlineVideoSearchFilter.Live, ct).ConfigureAwait(false))
            {
                biliCount++;
                yield return video;
            }
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  bilibili wbi filter={filter} results={biliCount}  {biliSw.ElapsedMilliseconds}ms");
            yield break;
        }
        if (source == OnlineVideoSearchSource.Kick && filter == OnlineVideoSearchFilter.Clips)
        {
            statusCallback?.Invoke($"Loading {sourceName} clips…");
            var kcSw = Stopwatch.StartNew();
            IReadOnlyList<OnlineVideoSearchResult> clips = await SearchKickClipsAsync(trimmedQuery, ct).ConfigureAwait(false);
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  kick clips results={clips.Count}  {kcSw.ElapsedMilliseconds}ms");
            foreach (OnlineVideoSearchResult clip in clips)
            {
                yield return clip;
            }
            yield break;
        }
        if (source == OnlineVideoSearchSource.SoundCloud)
        {
            statusCallback?.Invoke($"Searching {sourceName}…");
            var scSw = Stopwatch.StartNew();
            IReadOnlyList<OnlineVideoSearchResult> tracks = await SearchSoundCloudApiAsync(trimmedQuery, filter, ct).ConfigureAwait(false);
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  soundcloud api filter={filter} results={tracks.Count}  {scSw.ElapsedMilliseconds}ms");
            foreach (OnlineVideoSearchResult track in tracks)
            {
                yield return track;
            }
            yield break;
        }

        if (source == OnlineVideoSearchSource.Bandcamp)
        {
            statusCallback?.Invoke($"Searching {sourceName}…");
            var bcSw = Stopwatch.StartNew();
            IReadOnlyList<OnlineVideoSearchResult> tracks = await SearchBandcampApiAsync(trimmedQuery, filter, ct).ConfigureAwait(false);
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  bandcamp api filter={filter} results={tracks.Count}  {bcSw.ElapsedMilliseconds}ms");
            foreach (OnlineVideoSearchResult track in tracks)
            {
                yield return track;
            }
            yield break;
        }

        if (source == OnlineVideoSearchSource.Podcasts)
        {
            statusCallback?.Invoke($"Searching {sourceName}…");
            var podSw = Stopwatch.StartNew();
            IReadOnlyList<OnlineVideoSearchResult> episodes = await SearchPodcastsApiAsync(trimmedQuery, filter == OnlineVideoSearchFilter.Shows, ct).ConfigureAwait(false);
            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  podcasts api filter={filter} results={episodes.Count}  {podSw.ElapsedMilliseconds}ms");
            foreach (OnlineVideoSearchResult episode in episodes)
            {
                yield return episode;
            }
            yield break;
        }

        await (_ensureHelper is not null ? _ensureHelper(statusCallback, ct) : EnsureHelperAsync(statusCallback, ct)).ConfigureAwait(false);
        statusCallback?.Invoke($"Searching {sourceName}…");

        var sw = Stopwatch.StartNew();
        ProcessStartInfo psi = BuildSearchStartInfo(trimmedQuery, SearchStreamFetchCount, streamJsonLines: true, source);
        using Process process = await Task.Run(() => Process.Start(psi), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Failed to start yt-dlp process.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SearchStreamTimeout);

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int yielded = 0;
        bool completedNormally = false;

        try
        {
            while (yielded < SearchStreamFetchCount)
            {
                string? line;
                Exception? readError = null;
                try
                {
                    line = await process.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    KillProcessTree(process);
                    if (ct.IsCancellationRequested)
                    {
                        VideoWallpaperLog.Info("Search", "Cancel", $"r{rid}  stream cancelled after {yielded} items, {sw.ElapsedMilliseconds}ms");
                        throw;
                    }

                    // If we already streamed usable results before timeout, stop cleanly instead of discarding them.
                    if (yielded > 0)
                    {
                        VideoWallpaperLog.Warn("Search", "Timeout", $"r{rid}  stream timed out after {yielded} items, {sw.ElapsedMilliseconds}ms");
                        break;
                    }

                    readError = new TimeoutException("Online video resolution timed out.", ex);
                    line = null;
                }

                if (readError is not null)
                {
                    throw readError;
                }

                if (line is null)
                {
                    completedNormally = true;
                    break;
                }

                OnlineVideoSearchResult? item = ParseSearchResultLine(line, seenUrls, source);
                if (item is null)
                {
                    continue;
                }

                yielded++;
                yield return item;
            }

            if (completedNormally)
            {
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    KillProcessTree(process);
                    if (ct.IsCancellationRequested)
                    {
                        throw;
                    }

                    if (yielded == 0)
                    {
                        throw new TimeoutException("Online video resolution timed out.", ex);
                    }
                }

                string stderr = Safe.Try(
                    () => stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty,
                    fallback: string.Empty,
                    "OnlineVideoResolver.ReadSearchStreamStderr");
                if (stderr.Length == 0 && !stderrTask.IsCompleted)
                {
                    try
                    {
                        stderr = await stderrTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        stderr = string.Empty;
                    }
                }

                if (process.ExitCode != 0)
                {
                    string stderrSummary = string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr.Trim();
                    VideoWallpaperLog.Error(null, "OnlineVideoResolver.SearchStreamAsync", "Search", "Failed", $"r{rid}  yt-dlp exit={process.ExitCode}  yielded={yielded}  {sw.ElapsedMilliseconds}ms", $"stderr={stderrSummary}");
                    if (yielded == 0 && !(IsChannelSearchSource(source) && IsChannelMissingOrOfflineError(stderr)))
                    {
                        string detail = FirstNonEmptyLine(stderr);
                        throw new InvalidOperationException(string.IsNullOrEmpty(detail) ? $"Couldn't search {sourceName} right now. Try again." : detail);
                    }
                }
            }

            VideoWallpaperLog.Info("Search", "Done", $"r{rid}  stream results={yielded}  {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            if (Safe.Try(() => !process.HasExited, fallback: false, "OnlineVideoResolver.StreamHasExited"))
            {
                KillProcessTree(process);
            }
        }
    }

    internal static string SanitizeSearchQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(query.Length);
        bool prevSpace = true;
        foreach (char c in query)
        {
            if (c is '\r' or '\n' or '\t' || char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            sb.Append(c);
            prevSpace = false;
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    internal static bool TryNormalizeInputUrl(string? input, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        string trimmed = input?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.IndexOfAny([' ', '\t', '\r', '\n']) >= 0)
        {
            return false;
        }

        if (TryParseHttpUri(trimmed, out normalizedUrl, out _))
        {
            return true;
        }

        bool isBareWebUrl =
            trimmed.StartsWith("youtube.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.youtube.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("m.youtube.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("music.youtube.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("youtu.be/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("twitch.tv/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("bilibili.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("vimeo.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("podcasts.apple.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase);

        if (isBareWebUrl && TryParseHttpUri("https://" + trimmed, out normalizedUrl, out _))
        {
            return true;
        }

        normalizedUrl = string.Empty;
        return false;
    }

    internal static bool TryParseApplePodcastsUrl(string? url, out long showId, out long? episodeId)
    {
        showId = 0;
        episodeId = null;
        if (!TryParseHttpUri(url, out _, out Uri? uri) ||
            (!string.Equals(uri!.Host, "podcasts.apple.com", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Host, "www.podcasts.apple.com", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        Match idMatch = ApplePodcastIdRegex.Match(uri.AbsolutePath);
        if (!idMatch.Success ||
            !long.TryParse(idMatch.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out showId) ||
            showId <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> query = uri.Query.AsSpan().TrimStart('?');
        while (!query.IsEmpty)
        {
            int amp = query.IndexOf('&');
            ReadOnlySpan<char> part = amp >= 0 ? query[..amp] : query;
            query = amp >= 0 ? query[(amp + 1)..] : default;

            if (part.StartsWith("i=", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(part[2..], NumberStyles.None, CultureInfo.InvariantCulture, out long parsedEpId) &&
                parsedEpId > 0)
            {
                episodeId = parsedEpId;
                break;
            }
        }

        return true;
    }

    public async Task<OnlineVideoSearchResult?> CheckChannelLiveAsync(
        string channelName,
        OnlineVideoSearchSource source,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (source == OnlineVideoSearchSource.YouTube)
        {
            return null;
        }

        string normalized = NormalizeChannelName(channelName);
        if (normalized.Length == 0)
        {
            return null;
        }

        await (_ensureHelper is not null ? _ensureHelper(null, ct) : EnsureHelperAsync(null, ct)).ConfigureAwait(false);
        ProcessStartInfo psi = BuildChannelLiveCheckStartInfo(normalized, source);
        try
        {
            (int exitCode, string stdout, _) = _processRunner is not null
                ? await _processRunner(psi, ct).ConfigureAwait(false)
                : await RunProcessAsync(psi, ChannelLiveCheckTimeout, ct).ConfigureAwait(false);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return null;
            }

            string? firstLine = FirstNonEmptyLine(stdout);
            if (string.IsNullOrEmpty(firstLine))
            {
                return null;
            }

            return ParseLiveCheckLine(firstLine, normalized, source);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoResolver.CheckChannelLiveAsync");
            return null;
        }
    }

    internal static OnlineVideoSearchResult? ParseLiveCheckLine(string? jsonLine, string channelName, OnlineVideoSearchSource source)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        OnlineVideoSearchResult? parsed = ParseSearchResultLine(jsonLine, seen, source);
        if (parsed is null)
        {
            return null;
        }

        string canonicalUrl = BuildChannelRootUrl(channelName, source);
        string channel = string.IsNullOrWhiteSpace(parsed.Channel) ? channelName : parsed.Channel;
        return parsed with { Url = canonicalUrl, Channel = channel, Duration = null, IsLive = true, UploadedAgo = null };
    }

    internal static string NormalizeChannelName(string? input)
    {
        string trimmed = input?.Trim().TrimStart('@').Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.IndexOfAny([' ', '\t', '\r', '\n', '/', '\\', '?', '&', '#']) >= 0)
        {
            return string.Empty;
        }

        return trimmed;
    }

    internal static string BuildChannelRootUrl(string channelName, OnlineVideoSearchSource source)
    {
        string slug = NormalizeChannelName(channelName).ToLowerInvariant();
        return source switch
        {
            OnlineVideoSearchSource.Twitch => $"https://www.twitch.tv/{slug}",
            OnlineVideoSearchSource.Kick => $"https://kick.com/{slug}",
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Channel URLs are only valid for Twitch and Kick.")
        };
    }

    internal static bool IsKeywordSearchSource(OnlineVideoSearchSource source) =>
        source is OnlineVideoSearchSource.YouTube
            or OnlineVideoSearchSource.Bilibili
            or OnlineVideoSearchSource.SoundCloud
            or OnlineVideoSearchSource.Bandcamp
            or OnlineVideoSearchSource.YouTubeMusic
            or OnlineVideoSearchSource.Podcasts;

    internal static bool IsChannelSearchSource(OnlineVideoSearchSource source) =>
        source is OnlineVideoSearchSource.Twitch or OnlineVideoSearchSource.Kick;

    internal static IReadOnlyList<(OnlineVideoSearchFilter Filter, string Label)> GetSearchFilters(OnlineVideoSearchSource source) => source switch
    {
        OnlineVideoSearchSource.YouTube => [(OnlineVideoSearchFilter.Default, "Videos"), (OnlineVideoSearchFilter.Live, "Live"), (OnlineVideoSearchFilter.FourK, "4K"), (OnlineVideoSearchFilter.LongVideos, "Long"), (OnlineVideoSearchFilter.Playlists, "Playlists"), (OnlineVideoSearchFilter.Channels, "Channels")],
        OnlineVideoSearchSource.YouTubeMusic => [(OnlineVideoSearchFilter.Default, "Songs"), (OnlineVideoSearchFilter.Videos, "Videos"), (OnlineVideoSearchFilter.Albums, "Albums"), (OnlineVideoSearchFilter.Playlists, "Playlists"), (OnlineVideoSearchFilter.Episodes, "Episodes"), (OnlineVideoSearchFilter.Shows, "Podcasts")],
        OnlineVideoSearchSource.Podcasts => [(OnlineVideoSearchFilter.Default, "Episodes"), (OnlineVideoSearchFilter.Shows, "Shows")],
        OnlineVideoSearchSource.SoundCloud => [(OnlineVideoSearchFilter.Default, "Tracks"), (OnlineVideoSearchFilter.Albums, "Albums"), (OnlineVideoSearchFilter.Playlists, "Playlists")],
        OnlineVideoSearchSource.Bandcamp => [(OnlineVideoSearchFilter.Default, "Tracks"), (OnlineVideoSearchFilter.Albums, "Albums"), (OnlineVideoSearchFilter.Artists, "Artists")],
        OnlineVideoSearchSource.Bilibili => [(OnlineVideoSearchFilter.Default, "Videos"), (OnlineVideoSearchFilter.Live, "Live")],
        OnlineVideoSearchSource.Kick => [(OnlineVideoSearchFilter.Default, "Channel"), (OnlineVideoSearchFilter.Clips, "Clips")],
        _ => []
    };

    internal static string FormatSearchSourceName(OnlineVideoSearchSource source) => source switch
    {
        OnlineVideoSearchSource.Twitch => "Twitch",
        OnlineVideoSearchSource.Kick => "Kick",
        OnlineVideoSearchSource.Bilibili => "Bilibili",
        OnlineVideoSearchSource.SoundCloud => "SoundCloud",
        OnlineVideoSearchSource.Bandcamp => "Bandcamp",
        OnlineVideoSearchSource.YouTubeMusic => "YouTube Music",
        OnlineVideoSearchSource.Podcasts => "Podcasts",
        _ => "YouTube"
    };

    private static bool IsChannelMissingOrOfflineError(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        return stderr.Contains("not currently live", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("404", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("no video", StringComparison.OrdinalIgnoreCase);
    }

    internal static ProcessStartInfo BuildChannelLiveCheckStartInfo(string channelName, OnlineVideoSearchSource source)
    {
        var psi = CreateBaseYtDlpStartInfo();
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("--dump-json");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(BuildChannelRootUrl(channelName, source));
        return psi;
    }

    private static ProcessStartInfo CreateBaseYtDlpStartInfo() => new()
    {
        FileName = AppPaths.YtDlpExePath,
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    internal static ProcessStartInfo BuildSearchStartInfo(
        string query,
        int fetchCount,
        bool streamJsonLines = false,
        OnlineVideoSearchSource source = OnlineVideoSearchSource.Twitch)
    {
        var psi = CreateBaseYtDlpStartInfo();
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        psi.ArgumentList.Add("--flat-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--playlist-end");
        psi.ArgumentList.Add(fetchCount.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(streamJsonLines ? "--dump-json" : "--dump-single-json");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add($"{BuildChannelRootUrl(query, source)}/videos");
        return psi;
    }

    private static async Task<IReadOnlyList<OnlineVideoSearchResult>> SearchSoundCloudApiAsync(string query, OnlineVideoSearchFilter filter, CancellationToken ct)
    {
        (string kind, bool isContainer) = filter switch
        {
            OnlineVideoSearchFilter.Albums => ("albums", true),
            OnlineVideoSearchFilter.Playlists => ("playlists", true),
            _ => ("tracks", false)
        };
        string json = await SendSoundCloudGetAsync(
            $"search/{kind}?q={Uri.EscapeDataString(query)}&limit={SoundCloudApiLimit}",
            SoundCloudApiTimeout,
            throwOnError: true,
            ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Couldn't search SoundCloud right now. Try again.");
        return ParseSoundCloudApiResultsJson(json, isContainer);
    }

    private static async Task<string?> SendSoundCloudGetAsync(string pathAndQuery, TimeSpan timeout, bool throwOnError, CancellationToken ct)
    {
        string? clientId = await GetSoundCloudClientIdAsync(allowCache: true, timeout, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(clientId))
        {
            return throwOnError ? throw new InvalidOperationException("Couldn't search SoundCloud right now. Try again.") : null;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            string sep = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string url = $"https://api-v2.soundcloud.com/{pathAndQuery}{sep}client_id={Uri.EscapeDataString(clientId)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(DefaultUserAgent);

            using HttpResponseMessage response = await HttpHelper.Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (attempt == 0 && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Volatile.Write(ref _soundCloudClientId, null);
                clientId = await GetSoundCloudClientIdAsync(allowCache: false, timeout, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(clientId)) break;
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return throwOnError ? throw new InvalidOperationException("SoundCloud is temporarily limiting searches. Try again in a moment.") : null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return throwOnError ? throw new InvalidOperationException("Couldn't search SoundCloud right now. Try again.") : null;
            }

            return await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }

        return throwOnError ? throw new InvalidOperationException("Couldn't search SoundCloud right now. Try again.") : null;
    }

    private static async Task<IReadOnlyList<OnlineVideoSearchResult>> SearchBandcampApiAsync(string query, OnlineVideoSearchFilter filter, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SoundCloudApiTimeout);

        string searchFilter = filter switch
        {
            OnlineVideoSearchFilter.Albums => "a",
            OnlineVideoSearchFilter.Artists => "b",
            _ => "t"
        };
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("search_text", query);
            writer.WriteString("search_filter", searchFilter);
            writer.WriteBoolean("full_page", false);
            writer.WriteNull("fan_id");
            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://bandcamp.com/api/bcsearch_public_api/1/autocomplete_elastic")
        {
            Content = new ByteArrayContent(ms.ToArray())
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);

        using HttpResponseMessage response = await HttpHelper.Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException("Bandcamp is temporarily limiting searches. Try again in a moment.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Couldn't search Bandcamp right now. Try again.");
        }

        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ParseBandcampApiResultsJson(json, filter);
    }

    private static Task<IReadOnlyList<OnlineVideoSearchResult>> SearchPodcastsApiAsync(string query, bool showsOnly, CancellationToken ct) =>
        FetchPodcastsJsonAsync(
            $"https://itunes.apple.com/search?media=podcast&entity={(showsOnly ? "podcast" : "podcastEpisode")}&term={Uri.EscapeDataString(query)}&limit={PodcastSearchLimit}",
            showsOnly ? $"shows:{query}" : query,
            "Couldn't search podcasts right now. Try again.",
            ct,
            showsOnly);

    public Task<IReadOnlyList<OnlineVideoSearchResult>> LookupPodcastEpisodesAsync(long collectionId, CancellationToken ct = default) =>
        collectionId <= 0
            ? Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>([])
            : FetchPodcastsJsonAsync(
                $"https://itunes.apple.com/lookup?id={collectionId.ToString(CultureInfo.InvariantCulture)}&entity=podcastEpisode&limit={PodcastShowLookupLimit}",
                $"lookup:{collectionId.ToString(CultureInfo.InvariantCulture)}",
                "Couldn't load episodes for this show right now. Try again.",
                ct);

    private static async Task<IReadOnlyList<OnlineVideoSearchResult>> FetchPodcastsJsonAsync(
        string url,
        string cacheKey,
        string errorMessage,
        CancellationToken ct,
        bool showsOnly = false)
    {
        DateTime now = DateTime.UtcNow;
        if (_podcastSearchCache.TryGetValue(cacheKey, out var cached) && now < cached.ExpiresAtUtc)
        {
            return cached.Results;
        }

        _podcastSearchCache.TryRemove(cacheKey, out _);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SoundCloudApiTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);

        using HttpResponseMessage response = await HttpHelper.Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException("Apple Podcasts is temporarily limiting searches. Try again in a moment.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(errorMessage);
        }

        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        IReadOnlyList<OnlineVideoSearchResult> results = ParsePodcastsSearchJson(json, showsOnly);
        if (results.Count > 0)
        {
            if (_podcastSearchCache.Count >= PodcastSearchCacheMaxEntries)
            {
                string? oldestKey = null;
                DateTime oldestExpiry = DateTime.MaxValue;
                foreach (var entry in _podcastSearchCache)
                {
                    if (now >= entry.Value.ExpiresAtUtc)
                    {
                        _podcastSearchCache.TryRemove(entry.Key, out _);
                    }
                    else if (entry.Value.ExpiresAtUtc < oldestExpiry)
                    {
                        oldestExpiry = entry.Value.ExpiresAtUtc;
                        oldestKey = entry.Key;
                    }
                }

                if (_podcastSearchCache.Count >= PodcastSearchCacheMaxEntries && oldestKey is not null)
                {
                    _podcastSearchCache.TryRemove(oldestKey, out _);
                }
            }

            _podcastSearchCache[cacheKey] = (results, now.Add(PodcastSearchCacheTtl));
        }

        return results;
    }

    private static async Task<string?> PostInnerTubeAsync(
        string host,
        string clientName,
        string clientVersion,
        string endpoint,
        Action<Utf8JsonWriter> writeFields,
        CancellationToken ct,
        string? region = null,
        TimeSpan? timeout = null,
        string? querySuffix = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? SoundCloudApiTimeout);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("context");
            writer.WriteStartObject("client");
            writer.WriteString("clientName", clientName);
            writer.WriteString("clientVersion", clientVersion);
            writer.WriteString("hl", "en");
            if (region is not null) writer.WriteString("gl", region);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writeFields(writer);
            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/youtubei/v1/{endpoint}?prettyPrint=false{querySuffix}")
        {
            Content = new ByteArrayContent(ms.ToArray())
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
        request.Headers.Referrer = new Uri($"https://{host}/");
        request.Headers.TryAddWithoutValidation("Origin", $"https://{host}");

        using HttpResponseMessage response = await HttpHelper.Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
        {
            string label = string.Equals(clientName, "WEB_REMIX", StringComparison.Ordinal) ? "YouTube Music" : "YouTube";
            throw new InvalidOperationException($"{label} is temporarily limiting searches. Try again in a moment.");
        }

        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false)
            : null;
    }

    public Task<PagedSearchResults> SearchInnerTubePageAsync(
        string query,
        OnlineVideoSearchSource source,
        OnlineVideoSearchFilter filter,
        CancellationToken ct = default)
    {
        if (source == OnlineVideoSearchSource.YouTubeMusic)
        {
            string ytmParams = GetYouTubeMusicSearchParams(filter);
            bool isContainerFilter = filter is OnlineVideoSearchFilter.Albums or OnlineVideoSearchFilter.Playlists or OnlineVideoSearchFilter.Shows;
            return FetchPageAsync(
                (tok, itc, c) => PostInnerTubeAsync("music.youtube.com", "WEB_REMIX", "1.20240925.01.00", "search",
                    w => { if (tok is null) { w.WriteString("query", query); w.WriteString("params", ytmParams); } },
                    c, region: "US", querySuffix: tok is null ? null : YtmContinuationQuery(tok, itc)),
                json => ParseYouTubeMusicSearchCore(json, audioOnly: filter != OnlineVideoSearchFilter.Videos, isContainerFilter),
                prevToken: null, clickParams: null, "Couldn't search YouTube Music right now. Try again.", ct);
        }

        string? searchParams = GetYouTubeSearchParams(filter);
        return FetchPageAsync(
            (tok, _, c) => PostInnerTubeAsync("www.youtube.com", "WEB", "2.20240925.01.00", "search",
                w => { if (tok is null) { w.WriteString("query", query); if (searchParams is not null) w.WriteString("params", searchParams); } else w.WriteString("continuation", tok); },
                c),
            json => { var (items, next) = ParseYouTubeSearchPageJson(json, seenIds: null, filter); return (items, next, null); },
            prevToken: null, clickParams: null, DefaultSearchErrorMessage, ct);
    }

    private static async Task<PagedSearchResults> FetchPageAsync(
        Func<string?, string?, CancellationToken, Task<string?>> send,
        Func<string, (List<OnlineVideoSearchResult> Items, string? Next, string? Itc)> parse,
        string? prevToken,
        string? clickParams,
        string? nullError,
        CancellationToken ct)
    {
        string? json = await send(prevToken, clickParams, ct).ConfigureAwait(false);
        if (json is null)
            return prevToken is null && nullError is not null
                ? throw new InvalidOperationException(nullError)
                : new PagedSearchResults([]);

        (List<OnlineVideoSearchResult> items, string? next, string? nextItc) = parse(json);
        Func<CancellationToken, Task<PagedSearchResults>>? loadMore =
            items.Count > 0 && !string.IsNullOrWhiteSpace(next) && !string.Equals(next, prevToken, StringComparison.Ordinal)
                ? nextCt => FetchPageAsync(send, parse, next, nextItc, nullError, nextCt)
                : null;
        return new PagedSearchResults(items, loadMore);
    }

    private static string? GetYouTubeSearchParams(OnlineVideoSearchFilter filter) => filter switch
    {
        OnlineVideoSearchFilter.Live => YouTubeLiveSearchParams,
        OnlineVideoSearchFilter.FourK => YouTubeFourKSearchParams,
        OnlineVideoSearchFilter.LongVideos => YouTubeLongSearchParams,
        OnlineVideoSearchFilter.Playlists => YouTubePlaylistsSearchParams,
        OnlineVideoSearchFilter.Channels => YouTubeChannelsSearchParams,
        _ => null
    };

    private static string GetYouTubeMusicSearchParams(OnlineVideoSearchFilter filter) => filter switch
    {
        OnlineVideoSearchFilter.Videos => YouTubeMusicVideosParams,
        OnlineVideoSearchFilter.Albums => YouTubeMusicAlbumsParams,
        OnlineVideoSearchFilter.Playlists => YouTubeMusicPlaylistsParams,
        OnlineVideoSearchFilter.Episodes => YouTubeMusicEpisodesParams,
        OnlineVideoSearchFilter.Shows => YouTubeMusicPodcastsParams,
        _ => YouTubeMusicSongsParams
    };

    private static string YtmContinuationQuery(string token, string? clickParams) =>
        $"&ctoken={Uri.EscapeDataString(token)}&continuation={Uri.EscapeDataString(token)}" +
        (string.IsNullOrWhiteSpace(clickParams) ? string.Empty : $"&itct={Uri.EscapeDataString(clickParams)}");

    private static string? ExtractYouTubeContinuationToken(JsonProperty prop)
    {
        if (prop.NameEquals("continuationItemRenderer") &&
            TryGetProp(prop.Value, out JsonElement cc1, "continuationEndpoint", "continuationCommand"))
            return GetJsonString(cc1, "token");
        if (prop.NameEquals("continuationItemViewModel") &&
            TryGetProp(prop.Value, out JsonElement cc2, "continuationCommand", "innertubeCommand", "continuationCommand"))
            return GetJsonString(cc2, "token");
        return null;
    }

    private static bool TryReadYtmContinuation(JsonProperty prop, out string? next, out string? itc)
    {
        if (prop.NameEquals("nextContinuationData") && prop.Value.ValueKind == JsonValueKind.Object)
        {
            next = GetJsonString(prop.Value, "continuation");
            itc = GetJsonString(prop.Value, "clickTrackingParams");
            return true;
        }
        next = itc = null;
        return false;
    }

    internal static (List<OnlineVideoSearchResult> Items, string? ContinuationToken) ParseYouTubeSearchPageJson(
        string? json,
        HashSet<string>? seenIds = null,
        OnlineVideoSearchFilter filter = OnlineVideoSearchFilter.Default)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return ([], null);
        using (doc)
        {
            seenIds ??= new HashSet<string>(StringComparer.Ordinal);
            var items = new List<OnlineVideoSearchResult>();
            string? nextToken = null;
            string targetRenderer = filter switch
            {
                OnlineVideoSearchFilter.Playlists => "lockupViewModel",
                OnlineVideoSearchFilter.Channels => "channelRenderer",
                _ => "videoRenderer"
            };

            WalkJsonProperties(doc.RootElement, prop =>
            {
                if (prop.NameEquals(targetRenderer) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    OnlineVideoSearchResult? item = filter switch
                    {
                        OnlineVideoSearchFilter.Playlists => ParseYouTubeLockupViewModel(prop.Value, seenIds, allowPlaylist: true, fallbackChannel: null),
                        OnlineVideoSearchFilter.Channels => ParseYouTubeChannelRenderer(prop.Value, seenIds),
                        _ => TryParseYouTubeVideoRenderer(prop.Value, seenIds, out OnlineVideoSearchResult? v) ? v : null
                    };
                    if (item is not null) items.Add(item);
                    return false;
                }
                if (nextToken is null && ExtractYouTubeContinuationToken(prop) is { } tok)
                {
                    nextToken = tok;
                    return false;
                }
                return true;
            });

            return (items, nextToken);
        }
    }

    private static void WalkJsonProperties(JsonElement root, Func<JsonProperty, bool> visit)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            JsonElement current = stack.Pop();
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in current.EnumerateObject())
                {
                    if (visit(prop) && prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        stack.Push(prop.Value);
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                for (int i = current.GetArrayLength() - 1; i >= 0; i--)
                {
                    if (current[i].ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(current[i]);
                }
            }
        }
    }

    private static OnlineVideoSearchResult? ParseYouTubeLockupViewModel(
        JsonElement l,
        HashSet<string> seenIds,
        bool allowPlaylist,
        string? fallbackChannel)
    {
        string? contentType = GetJsonString(l, "contentType");
        bool isPlaylist = string.Equals(contentType, "LOCKUP_CONTENT_TYPE_PLAYLIST", StringComparison.Ordinal);
        if (allowPlaylist != isPlaylist) return null;
        if (!isPlaylist && !string.Equals(contentType, "LOCKUP_CONTENT_TYPE_VIDEO", StringComparison.Ordinal)) return null;

        string? id = GetJsonString(l, "contentId");
        if (!IsSafeVideoId(id) || !seenIds.Add(id!)) return null;
        if (!TryGetProp(l, out JsonElement lm, "metadata", "lockupMetadataViewModel")) return null;

        string? title = TryGetProp(lm, out JsonElement t, "title") ? SanitizeTextOrNull(GetJsonString(t, "content")) : null;
        if (title is null) return null;

        string? channel = null;
        string? viewCount = null;
        string? uploadedAgo = null;
        if (TryGetProp(lm, out JsonElement rows, "metadata", "contentMetadataViewModel", "metadataRows") &&
            rows.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (!row.TryGetProperty("metadataParts", out JsonElement parts) || parts.ValueKind != JsonValueKind.Array) continue;
                foreach (JsonElement part in parts.EnumerateArray())
                {
                    string? txt = TryGetProp(part, out JsonElement pt, "text") ? SanitizeTextOrNull(GetJsonString(pt, "content")) : null;
                    if (txt is null) continue;
                    if (isPlaylist)
                    {
                        if (channel is null && txt is not ("Playlist" or "View full playlist")) channel = txt;
                    }
                    else if (txt.Contains("view", StringComparison.OrdinalIgnoreCase) || txt.Contains("watching", StringComparison.OrdinalIgnoreCase))
                        viewCount ??= txt;
                    else if (txt.EndsWith("ago", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("Streamed ", StringComparison.OrdinalIgnoreCase))
                        uploadedAgo ??= txt;
                    else
                        channel ??= txt;
                }
                if (isPlaylist && channel is not null) break;
            }
        }

        bool isLive = false;
        string? duration = null;
        string? badgeText = null;
        string? thumbnailUrl = null;
        if (TryGetProp(l, out JsonElement ci, "contentImage"))
        {
            foreach (JsonElement badge in EnumeratePropertyObjects(ci, "thumbnailBadgeViewModel"))
            {
                string? txt = SanitizeTextOrNull(GetJsonString(badge, "text"));
                if (GetJsonString(badge, "badgeStyle")?.Contains("LIVE", StringComparison.OrdinalIgnoreCase) == true)
                {
                    isLive = true;
                    break;
                }
                if (txt is null) continue;
                badgeText ??= txt;
                if (DurationTextRegex.IsMatch(txt)) duration = txt;
            }

            foreach (JsonElement img in EnumeratePropertyObjects(ci, "image"))
            {
                if (img.TryGetProperty("sources", out JsonElement sources) && (thumbnailUrl = PickLargestUrl(sources)) is not null)
                    break;
            }
        }

        if (!isPlaylist)
        {
            thumbnailUrl ??= $"https://i.ytimg.com/vi/{id}/mqdefault.jpg";
            channel ??= fallbackChannel;
        }

        return new OnlineVideoSearchResult(
            isPlaylist ? $"https://www.youtube.com/playlist?list={id}" : $"https://www.youtube.com/watch?v={id}",
            title,
            thumbnailUrl,
            isLive || isPlaylist ? null : duration,
            channel,
            isLive,
            isPlaylist ? badgeText : viewCount,
            isLive || isPlaylist ? null : uploadedAgo,
            IsAudioOnly: false,
            IsContainer: isPlaylist);
    }

    private static OnlineVideoSearchResult? ParseYouTubeChannelRenderer(JsonElement c, HashSet<string> seenIds)
    {
        string? channelId = GetJsonString(c, "channelId");
        if (!IsSafeVideoId(channelId) || !seenIds.Add(channelId!)) return null;

        string? title = c.TryGetProperty("title", out JsonElement t) ? SanitizeTextOrNull(GetInnerTubeText(t)) : null;
        if (title is null) return null;

        // InnerTube swaps these on channelRenderer: videoCountText = "713K subscribers", subscriberCountText = "@handle".
        string? subText = c.TryGetProperty("videoCountText", out JsonElement vc) ? SanitizeTextOrNull(GetInnerTubeText(vc)) : null;
        string? handle = c.TryGetProperty("subscriberCountText", out JsonElement sc) ? SanitizeTextOrNull(GetInnerTubeText(sc)) : null;
        string? thumbUrl = TryGetProp(c, out JsonElement thumbs, "thumbnail", "thumbnails") ? PickLargestUrl(thumbs) : null;

        return new OnlineVideoSearchResult(
            $"https://www.youtube.com/channel/{channelId}",
            title,
            thumbUrl,
            Duration: null,
            Channel: handle,
            IsLive: false,
            ViewCount: subText,
            UploadedAgo: null,
            IsAudioOnly: false,
            IsContainer: true);
    }

    private static string? PickLargestUrl(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array) return null;
        string? bestUrl = null;
        int bestWidth = -1;
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            int w = GetJsonInt(item, "width");
            if (w > bestWidth && NormalizeHttpUrl(GetJsonString(item, "url")) is { } url)
            {
                bestUrl = url;
                bestWidth = w;
            }
        }
        return bestUrl;
    }

    private static string? NormalizeHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string candidate = raw.StartsWith("//", StringComparison.Ordinal) ? "https:" + raw : raw;
        return TryParseHttpUri(candidate, out string url, out _) ? url : null;
    }

    private static bool TryParseJson(string? json, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JsonDocument? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try { doc = JsonDocument.Parse(json); return true; }
        catch (JsonException) { return false; }
    }

    private static bool TryGetProp(JsonElement root, out JsonElement value, params ReadOnlySpan<string> path)
    {
        value = root;
        foreach (string key in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return false;
        }
        return value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
    }

    private static bool TryParseYouTubeVideoRenderer(
        JsonElement v,
        HashSet<string> seenIds,
        out OnlineVideoSearchResult? result)
    {
        result = null;
        if (v.TryGetProperty("upcomingEventData", out JsonElement upcoming) && upcoming.ValueKind == JsonValueKind.Object) return false;

        string? videoId = GetJsonString(v, "videoId");
        if (!IsSafeVideoId(videoId) || !seenIds.Add(videoId!)) return false;

        string title = SanitizeTitle(v.TryGetProperty("title", out JsonElement t) ? GetInnerTubeText(t) : null);
        if (string.IsNullOrWhiteSpace(title)) return false;

        bool isLive = false;
        if (v.TryGetProperty("badges", out JsonElement badges) && badges.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement b in badges.EnumerateArray())
            {
                if (b.ValueKind == JsonValueKind.Object &&
                    b.TryGetProperty("metadataBadgeRenderer", out JsonElement mbr) &&
                    mbr.ValueKind == JsonValueKind.Object &&
                    string.Equals(GetJsonString(mbr, "style"), "BADGE_STYLE_TYPE_LIVE_NOW", StringComparison.Ordinal))
                {
                    isLive = true;
                    break;
                }
            }
        }

        string? duration = !isLive && v.TryGetProperty("lengthText", out JsonElement len)
            ? SanitizeTextOrNull(GetInnerTubeText(len))
            : null;
        string? channel = v.TryGetProperty("ownerText", out JsonElement owner)
            ? SanitizeTextOrNull(GetInnerTubeText(owner))
            : null;
        string? viewCount = v.TryGetProperty("shortViewCountText", out JsonElement views)
            ? SanitizeTextOrNull(GetInnerTubeText(views))
            : null;
        string? uploadedAgo = !isLive && v.TryGetProperty("publishedTimeText", out JsonElement age)
            ? SanitizeTextOrNull(GetInnerTubeText(age))
            : null;
        string? thumbnailUrl = v.TryGetProperty("thumbnail", out JsonElement thumbObj) && thumbObj.ValueKind == JsonValueKind.Object
            ? SelectSearchThumbnailUrl(thumbObj, videoId, OnlineVideoSearchSource.YouTube)
            : $"https://i.ytimg.com/vi/{videoId}/mqdefault.jpg";

        result = new OnlineVideoSearchResult(
            $"https://www.youtube.com/watch?v={videoId}",
            title,
            thumbnailUrl,
            duration,
            channel,
            isLive,
            viewCount,
            uploadedAgo,
            IsAudioOnly: false);
        return true;
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseYouTubeMusicSearchJson(string? json, bool audioOnly = true, bool isContainerFilter = false) =>
        ParseYouTubeMusicSearchCore(json, audioOnly, isContainerFilter).Items;

    private static (List<OnlineVideoSearchResult> Items, string? NextToken, string? ClickParams) ParseYouTubeMusicSearchCore(
        string? json, bool audioOnly, bool isContainerFilter)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return ([], null, null);
        using (doc)
        {
            var results = new List<OnlineVideoSearchResult>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            string? nextToken = null;
            string? clickParams = null;
            WalkJsonProperties(doc.RootElement, prop =>
            {
                if (prop.NameEquals("musicResponsiveListItemRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    OnlineVideoSearchResult? item = isContainerFilter
                        ? ParseYouTubeMusicContainer(prop.Value, seenIds)
                        : ParseYouTubeMusicTrack(prop.Value, seenIds, audioOnly, splitMeta: true);
                    if (item is not null) results.Add(item);
                    return false;
                }
                if (nextToken is null && TryReadYtmContinuation(prop, out nextToken, out clickParams)) return false;
                return true;
            });
            return (results, nextToken, clickParams);
        }
    }

    private static OnlineVideoSearchResult? ParseYouTubeMusicContainer(JsonElement r, HashSet<string> seenIds)
    {
        if (!TryGetProp(r, out JsonElement cols, "flexColumns") || cols.ValueKind != JsonValueKind.Array || cols.GetArrayLength() == 0) return null;
        string? title = SanitizeTextOrNull(GetFlexColumnText(cols[0]));
        if (title is null) return null;

        string? browseId = TryGetProp(r, out JsonElement be, "navigationEndpoint", "browseEndpoint") ? GetJsonString(be, "browseId") : null;
        if (!IsSafeVideoId(browseId) || !seenIds.Add(browseId!)) return null;

        string? channel = null;
        string? meta = null;
        if (cols.GetArrayLength() > 1 && GetFlexColumnText(cols[1]) is { Length: > 0 } cMeta)
        {
            string[] parts = cMeta.Split('•', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                channel = SanitizeTextOrNull(parts[0] is "Album" or "Single" or "EP" && parts.Length > 1 ? parts[1] : parts[0]);
                meta = parts.Length > 1 ? SanitizeTextOrNull(parts[^1]) : null;
                if (string.Equals(meta, channel, StringComparison.Ordinal)) meta = null;
            }
        }

        return new OnlineVideoSearchResult(
            $"https://music.youtube.com/browse/{browseId}",
            title,
            PickYouTubeMusicThumbnail(r, upgradeTo544: true, allowNonSquare: true),
            Duration: null,
            Channel: channel,
            IsLive: false,
            ViewCount: NormalizePlayCountLabel(meta),
            UploadedAgo: null,
            IsAudioOnly: true,
            IsContainer: true);
    }

    private static OnlineVideoSearchResult? ParseYouTubeMusicTrack(JsonElement r, HashSet<string> seenIds, bool audioOnly, bool splitMeta)
    {
        if (!TryGetProp(r, out JsonElement pid, "playlistItemData")) return null;
        string? videoId = GetJsonString(pid, "videoId");
        if (!IsSafeVideoId(videoId) || !seenIds.Add(videoId!)) return null;

        if (!TryGetProp(r, out JsonElement cols, "flexColumns") || cols.ValueKind != JsonValueKind.Array || cols.GetArrayLength() == 0) return null;
        string? title = SanitizeTextOrNull(GetFlexColumnText(cols[0]));
        if (title is null) return null;

        string? channel = null;
        string? duration = null;
        if (cols.GetArrayLength() > 1 && GetFlexColumnText(cols[1]) is { Length: > 0 } meta)
        {
            if (splitMeta)
            {
                string[] parts = meta.Split('•', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    if (DurationTextRegex.IsMatch(parts[^1])) duration = parts[^1];
                    string? rawChannel = parts.Length > 2 && parts[0] is "Song" or "Video"
                        ? parts[1]
                        : (parts.Length == 1 && duration is not null ? null : parts[0]);
                    channel = SanitizeTextOrNull(rawChannel);
                }
            }
            else
            {
                channel = SanitizeTextOrNull(meta);
            }
        }

        if (duration is null &&
            TryGetProp(r, out JsonElement fcols, "fixedColumns") && fcols.ValueKind == JsonValueKind.Array && fcols.GetArrayLength() > 0 &&
            TryGetProp(fcols[0], out JsonElement ft, "musicResponsiveListItemFixedColumnRenderer", "text"))
        {
            duration = SanitizeTextOrNull(GetInnerTubeText(ft));
        }

        string? viewCount = cols.GetArrayLength() > 2 ? NormalizePlayCountLabel(SanitizeTextOrNull(GetFlexColumnText(cols[2]))) : null;
        return new OnlineVideoSearchResult(
            audioOnly ? $"https://music.youtube.com/watch?v={videoId}" : $"https://www.youtube.com/watch?v={videoId}",
            title,
            PickYouTubeMusicThumbnail(r, upgradeTo544: true, allowNonSquare: true),
            duration,
            channel,
            IsLive: false,
            viewCount,
            UploadedAgo: null,
            IsAudioOnly: audioOnly);
    }

    public Task<PagedSearchResults> LookupBrowsePageAsync(string url, CancellationToken ct = default)
    {
        if (!TryParseHttpUri(url, out _, out Uri? uri) || uri is null) return Task.FromResult(new PagedSearchResults([]));

        if (IsYouTubeMusicSource(uri.Host) && uri.AbsolutePath.StartsWith("/browse/", StringComparison.OrdinalIgnoreCase))
        {
            string ytmBrowseId = Uri.UnescapeDataString(uri.AbsolutePath["/browse/".Length..]).Trim('/');
            return IsSafeVideoId(ytmBrowseId)
                ? FetchPageAsync(
                    (tok, itc, c) => PostInnerTubeAsync("music.youtube.com", "WEB_REMIX", "1.20240925.01.00", "browse",
                        w => { if (tok is null) w.WriteString("browseId", ytmBrowseId); },
                        c, region: "US", querySuffix: tok is null ? null : YtmContinuationQuery(tok, itc)),
                    ParseYouTubeMusicBrowseCore,
                    prevToken: null, clickParams: null, nullError: null, ct)
                : Task.FromResult(new PagedSearchResults([]));
        }

        if (IsSoundCloudSource(null, uri.Host) && uri.AbsolutePath.StartsWith("/playlists/", StringComparison.OrdinalIgnoreCase))
        {
            string id = uri.AbsolutePath["/playlists/".Length..].Trim('/');
            return long.TryParse(id, CultureInfo.InvariantCulture, out long playlistId) && playlistId > 0
                ? FetchSoundCloudPlaylistPageAsync(playlistId, ct)
                : Task.FromResult(new PagedSearchResults([]));
        }

        if (IsBandcampSource(null, uri.Host))
        {
            return FetchBandcampBrowseAsync(uri, ct);
        }

        if (!IsYouTubeUrl(url)) return Task.FromResult(new PagedSearchResults([]));
        (string? browseId, string? tabParams) = uri.AbsolutePath switch
        {
            var p when p.StartsWith("/playlist", StringComparison.OrdinalIgnoreCase) && GetQueryParam(uri.Query, "list") is { } list && IsSafeVideoId(list) => ("VL" + list, (string?)null),
            var p when p.StartsWith("/channel/", StringComparison.OrdinalIgnoreCase) && Uri.UnescapeDataString(p["/channel/".Length..]).Trim('/') is { } cid && IsSafeVideoId(cid) => (cid, YouTubeChannelVideosTabParams),
            _ => (null, null)
        };
        return browseId is null
            ? Task.FromResult(new PagedSearchResults([]))
            : FetchPageAsync(
                (tok, _, c) => PostInnerTubeAsync("www.youtube.com", "WEB", "2.20240925.01.00", "browse",
                    w => { if (tok is null) { w.WriteString("browseId", browseId); if (tabParams is not null) w.WriteString("params", tabParams); } else w.WriteString("continuation", tok); },
                    c),
                json => { var (items, next) = ParseYouTubeBrowseCore(json); return (items, next, null); },
                prevToken: null, clickParams: null, nullError: null, ct);
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseYouTubeBrowseJson(string? json) =>
        ParseYouTubeBrowseCore(json).Items;

    private static (List<OnlineVideoSearchResult> Items, string? NextToken) ParseYouTubeBrowseCore(string? json)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return ([], null);
        using (doc)
        {
            string? fallbackChannel = null;
            string? nextToken = null;
            var results = new List<OnlineVideoSearchResult>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            WalkJsonProperties(doc.RootElement, prop =>
            {
                if (fallbackChannel is null && prop.NameEquals("pageHeaderViewModel") &&
                    TryGetProp(prop.Value, out JsonElement txt, "title", "dynamicTextViewModel", "text"))
                {
                    fallbackChannel = SanitizeTextOrNull(GetJsonString(txt, "content"));
                    return false;
                }
                if (prop.NameEquals("lockupViewModel") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (ParseYouTubeLockupViewModel(prop.Value, seenIds, allowPlaylist: false, fallbackChannel: null) is { } item)
                        results.Add(item);
                    return false;
                }
                if (nextToken is null && ExtractYouTubeContinuationToken(prop) is { } tok)
                {
                    nextToken = tok;
                    return false;
                }
                return true;
            });

            if (fallbackChannel is not null)
            {
                for (int i = 0; i < results.Count; i++)
                {
                    if (results[i].Channel is null) results[i] = results[i] with { Channel = fallbackChannel };
                }
            }
            return (results, nextToken);
        }
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseYouTubeMusicBrowseJson(string? json) =>
        ParseYouTubeMusicBrowseCore(json).Items;

    private static (List<OnlineVideoSearchResult> Items, string? NextToken, string? ClickParams) ParseYouTubeMusicBrowseCore(string? json)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return ([], null, null);
        using (doc)
        {
            string? fallbackThumb = null;
            string? fallbackChannel = null;
            string? nextToken = null;
            string? clickParams = null;
            var results = new List<OnlineVideoSearchResult>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            WalkJsonProperties(doc.RootElement, prop =>
            {
                if (fallbackThumb is null && fallbackChannel is null &&
                    prop.NameEquals("musicResponsiveHeaderRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    fallbackThumb = PickYouTubeMusicThumbnail(prop.Value, upgradeTo544: true, allowNonSquare: true);
                    if (prop.Value.TryGetProperty("straplineTextOne", out JsonElement strap))
                        fallbackChannel = SanitizeTextOrNull(GetInnerTubeText(strap));
                    return false;
                }
                if (prop.NameEquals("musicResponsiveListItemRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (ParseYouTubeMusicTrack(prop.Value, seenIds, audioOnly: true, splitMeta: false) is { } track)
                        results.Add(track);
                    return false;
                }
                if (prop.NameEquals("musicMultiRowListItemRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (ParseYouTubeMusicPodcastEpisode(prop.Value, seenIds) is { } ep)
                        results.Add(ep);
                    return false;
                }
                if (nextToken is null && TryReadYtmContinuation(prop, out nextToken, out clickParams)) return false;
                return true;
            });

            if (fallbackThumb is not null || fallbackChannel is not null)
            {
                for (int i = 0; i < results.Count; i++)
                {
                    OnlineVideoSearchResult r = results[i];
                    if (r.ThumbnailUrl is null || r.Channel is null)
                        results[i] = r with { ThumbnailUrl = r.ThumbnailUrl ?? fallbackThumb, Channel = r.Channel ?? fallbackChannel };
                }
            }
            return (results, nextToken, clickParams);
        }
    }

    private static OnlineVideoSearchResult? ParseYouTubeMusicPodcastEpisode(JsonElement m, HashSet<string> seenIds)
    {
        string? videoId = TryGetProp(m, out JsonElement we, "onTap", "watchEndpoint") ? GetJsonString(we, "videoId") : null;
        if (!IsSafeVideoId(videoId) || !seenIds.Add(videoId!)) return null;

        string? title = m.TryGetProperty("title", out JsonElement t) ? SanitizeTextOrNull(GetInnerTubeText(t)) : null;
        if (title is null) return null;

        string? viewCount = null;
        string? uploadedAgo = null;
        if (m.TryGetProperty("subtitle", out JsonElement sub) && GetInnerTubeText(sub) is { Length: > 0 } subText)
        {
            string[] parts = subText.Split('•', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0) viewCount = SanitizeTextOrNull(parts[0]);
            if (parts.Length > 1) uploadedAgo = SanitizeTextOrNull(parts[1]);
        }

        string? duration = TryGetProp(m, out JsonElement ppt, "playbackProgress", "musicPlaybackProgressRenderer", "playbackProgressText")
            ? SanitizeTextOrNull(GetInnerTubeText(ppt)?.Trim(' ', '•'))
            : null;

        return new OnlineVideoSearchResult(
            $"https://music.youtube.com/watch?v={videoId}",
            title,
            PickYouTubeMusicThumbnail(m, upgradeTo544: true, allowNonSquare: true),
            duration,
            Channel: null,
            IsLive: false,
            viewCount,
            uploadedAgo,
            IsAudioOnly: true);
    }

    internal static string? GetQueryParam(string query, string key)
    {
        if (query.Length < key.Length + 2) return null;
        string prefix = key + "=";
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && part.Length > prefix.Length)
                return Uri.UnescapeDataString(part[prefix.Length..]);
        }
        return null;
    }

    private static async Task<string?> TryFetchYouTubeMusicArtworkUrlAsync(string videoId, CancellationToken ct)
    {
        try
        {
            string? json = await PostInnerTubeAsync("music.youtube.com", "WEB_REMIX", "1.20240925.01.00", "next", w => w.WriteString("videoId", videoId), ct, region: "US").ConfigureAwait(false);
            return ParseYouTubeMusicNextArtworkUrl(json, videoId);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) { Safe.Ignore(ex, "OnlineVideoResolver.TryFetchYouTubeMusicArtworkUrlAsync"); return null; }
    }

    internal static string? ParseYouTubeMusicNextArtworkUrl(string? json, string videoId)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(videoId)) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }

        using (doc)
        {
            foreach (JsonElement r in EnumeratePropertyObjects(doc.RootElement, "playlistPanelVideoRenderer"))
            {
                if (string.Equals(GetJsonString(r, "videoId"), videoId, StringComparison.Ordinal))
                {
                    return PickYouTubeMusicThumbnail(r, upgradeTo544: false);
                }
            }
            return null;
        }
    }

    private static IEnumerable<JsonElement> EnumeratePropertyObjects(JsonElement root, string propName)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            JsonElement current = stack.Pop();
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in current.EnumerateObject())
                {
                    if (prop.NameEquals(propName) && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        yield return prop.Value;
                    }
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        stack.Push(prop.Value);
                    }
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                // Push in reverse so items yield in document order.
                for (int i = current.GetArrayLength() - 1; i >= 0; i--)
                {
                    JsonElement item = current[i];
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(item);
                }
            }
        }
    }

    private static string? GetFlexColumnText(JsonElement col) =>
        col.ValueKind == JsonValueKind.Object &&
        col.TryGetProperty("musicResponsiveListItemFlexColumnRenderer", out JsonElement ren) && ren.ValueKind == JsonValueKind.Object &&
        ren.TryGetProperty("text", out JsonElement text)
            ? GetInnerTubeText(text)
            : null;

    private static string? GetInnerTubeText(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty("simpleText", out JsonElement simple) && simple.ValueKind == JsonValueKind.String)
        {
            return simple.GetString();
        }
        if (!obj.TryGetProperty("runs", out JsonElement runs) || runs.ValueKind != JsonValueKind.Array) return null;

        var sb = new StringBuilder();
        foreach (JsonElement run in runs.EnumerateArray())
        {
            if (run.ValueKind == JsonValueKind.Object &&
                run.TryGetProperty("text", out JsonElement runText) &&
                runText.ValueKind == JsonValueKind.String)
            {
                sb.Append(runText.GetString());
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static string? NormalizePlayCountLabel(string? text)
    {
        if (text is null) return null;
        if (text.EndsWith(" plays", StringComparison.OrdinalIgnoreCase)) return string.Concat(text.AsSpan(0, text.Length - 6), " views");
        if (text.EndsWith(" play", StringComparison.OrdinalIgnoreCase)) return string.Concat(text.AsSpan(0, text.Length - 5), " view");
        return text;
    }

    private static string? PickYouTubeMusicThumbnail(JsonElement renderer, bool upgradeTo544, bool allowNonSquare = false)
    {
        if (renderer.ValueKind != JsonValueKind.Object ||
            !renderer.TryGetProperty("thumbnail", out JsonElement thumbObj) || thumbObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (thumbObj.TryGetProperty("musicThumbnailRenderer", out JsonElement mtr))
        {
            if (mtr.ValueKind != JsonValueKind.Object ||
                !mtr.TryGetProperty("thumbnail", out JsonElement nested) || nested.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            thumbObj = nested;
        }

        if (!thumbObj.TryGetProperty("thumbnails", out JsonElement thumbs) || thumbs.ValueKind != JsonValueKind.Array) return null;

        string? bestUrl = null;
        int bestWidth = -1;
        string? fallbackUrl = null;
        int fallbackWidth = -1;
        foreach (JsonElement t in thumbs.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            int w = GetJsonInt(t, "width");
            int h = GetJsonInt(t, "height");
            if (w <= 0 || h <= 0) continue;
            if (NormalizeHttpUrl(GetJsonString(t, "url")) is not { } url) continue;
            if (w == h && w > bestWidth)
            {
                bestUrl = url;
                bestWidth = w;
            }
            else if (allowNonSquare && w > fallbackWidth)
            {
                fallbackUrl = url;
                fallbackWidth = w;
            }
        }

        string? chosen = bestUrl ?? fallbackUrl;
        return bestUrl is not null && upgradeTo544 && bestUrl.Contains("googleusercontent.com", StringComparison.OrdinalIgnoreCase)
            ? GoogleThumbSizeRegex.Replace(bestUrl, "=w544-h544")
            : chosen;
    }

    internal static bool IsSafeVideoId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.IndexOfAny([' ', '/', '?', '&', '#']) < 0;

    internal static string? TryGetQueryVideoId(Uri uri) =>
        GetQueryParam(uri.Query, "v") is { } id && IsSafeVideoId(id) ? id : null;

    private static async Task<PagedSearchResults> FetchBandcampBrowseAsync(Uri uri, CancellationToken ct)
    {
        bool isAlbum = uri.AbsolutePath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase);
        string origin = uri.GetLeftPart(UriPartial.Authority);
        string fetchUrl = isAlbum || uri.AbsolutePath.StartsWith("/music", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : origin + "/music";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SoundCloudApiTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, fetchUrl);
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
        using HttpResponseMessage response = await HttpHelper.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return new PagedSearchResults([]);

        Uri finalUri = response.RequestMessage?.RequestUri ?? uri;
        string finalOrigin = finalUri.GetLeftPart(UriPartial.Authority);
        bool finalIsAlbum = finalUri.AbsolutePath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase);
        string pageHtml = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        IReadOnlyList<OnlineVideoSearchResult> items = finalIsAlbum
            ? ParseBandcampAlbumHtml(pageHtml, finalOrigin)
            : ParseBandcampArtistHtml(pageHtml, finalOrigin);
        return new PagedSearchResults(items);
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseBandcampAlbumHtml(string? pageHtml, string origin)
    {
        if (string.IsNullOrWhiteSpace(pageHtml)) return [];
        Match m = BandcampTralbumRegex.Match(pageHtml);
        if (!m.Success) return [];

        string decoded = WebUtility.HtmlDecode(m.Groups["json"].Value);
        if (!TryParseJson(decoded, out JsonDocument? doc)) return [];
        using (doc)
        {
            if (!TryGetProp(doc.RootElement, out JsonElement trackInfo, "trackinfo") || trackInfo.ValueKind != JsonValueKind.Array)
                return [];

            string? artist = SanitizeTextOrNull(GetJsonString(doc.RootElement, "artist"));
            long artId = GetJsonLong(doc.RootElement, "art_id");
            string? artUrl = artId > 0 ? $"https://f4.bcbits.com/img/a{artId}_2.jpg" : null;
            var results = new List<OnlineVideoSearchResult>(trackInfo.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement t in trackInfo.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                string? link = GetJsonString(t, "title_link");
                if (string.IsNullOrWhiteSpace(link) || !link.StartsWith('/') || link.StartsWith("//", StringComparison.Ordinal)) continue;
                if (!TryGetProp(t, out _, "file")) continue;
                string? title = SanitizeTextOrNull(GetJsonString(t, "title"));
                if (title is null) continue;
                string trackUrl = origin + link;
                if (!seen.Add(trackUrl)) continue;
                double secs = GetJsonDouble(t, "duration");
                results.Add(new OnlineVideoSearchResult(
                    trackUrl, title, artUrl, secs > 0 ? FormatDuration(secs) : null, artist, IsLive: false, IsAudioOnly: true));
            }
            return results;
        }
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseBandcampArtistHtml(string? pageHtml, string origin)
    {
        if (string.IsNullOrWhiteSpace(pageHtml)) return [];
        var results = new List<OnlineVideoSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRelease(string? relPath, string? rawTitle, string? thumbUrl)
        {
            if (string.IsNullOrWhiteSpace(relPath) || !relPath.StartsWith('/') || relPath.StartsWith("//", StringComparison.Ordinal)) return;
            string? title = SanitizeTextOrNull(WebUtility.HtmlDecode(rawTitle));
            if (title is null) return;
            string url = origin + relPath;
            if (!seen.Add(url)) return;
            results.Add(new OnlineVideoSearchResult(
                url, title, NormalizeHttpUrl(thumbUrl), Duration: null, Channel: null, IsLive: false,
                IsAudioOnly: true, IsContainer: relPath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase)));
        }

        foreach (Match m in BandcampGridItemRegex.Matches(pageHtml))
            AddRelease(m.Groups["href"].Value, m.Groups["title"].Value, m.Groups["img"].Value);

        Match ci = BandcampClientItemsRegex.Match(pageHtml);
        if (ci.Success && TryParseJson(WebUtility.HtmlDecode(ci.Groups["json"].Value), out JsonDocument? doc))
        {
            using (doc)
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        long artId = GetJsonLong(item, "art_id");
                        AddRelease(GetJsonString(item, "page_url"), GetJsonString(item, "title"), artId > 0 ? $"https://f4.bcbits.com/img/a{artId}_2.jpg" : null);
                    }
                }
            }
        }
        return results;
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseBandcampApiResultsJson(string? json, OnlineVideoSearchFilter filter = OnlineVideoSearchFilter.Default)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return [];
        using (doc)
        {
            if (!TryGetProp(doc.RootElement, out JsonElement items, "auto", "results") || items.ValueKind != JsonValueKind.Array)
                return [];

            string expectedType = filter switch
            {
                OnlineVideoSearchFilter.Albums => "a",
                OnlineVideoSearchFilter.Artists => "b",
                _ => "t"
            };
            bool isContainer = expectedType != "t";
            var results = new List<OnlineVideoSearchResult>(items.GetArrayLength());
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(GetJsonString(item, "type"), expectedType, StringComparison.Ordinal)) continue;

                string? rawUrl = expectedType == "b" ? GetJsonString(item, "item_url_root") : GetJsonString(item, "item_url_path");
                if (!TryParseHttpUri(rawUrl, out string itemUrl, out _)) continue;

                string? title = SanitizeTextOrNull(GetJsonString(item, "name"));
                if (title is null || !seenUrls.Add(itemUrl)) continue;

                string? channel = SanitizeTextOrNull(GetJsonString(item, "band_name"));
                long artId = GetJsonLong(item, "art_id");
                // autocomplete_elastic omits the 'a' prefix on track img URLs (404); rebuild from art_id when present.
                string? thumbnailUrl = artId > 0
                    ? $"https://f4.bcbits.com/img/a{artId}_2.jpg"
                    : (TryParseHttpUri(NormalizeThumbnailUrl(GetJsonString(item, "img")), out string fallbackImg, out _) ? fallbackImg : null);

                results.Add(new OnlineVideoSearchResult(
                    itemUrl, title, thumbnailUrl, Duration: null, channel, IsLive: false,
                    ViewCount: null, UploadedAgo: null, IsAudioOnly: true, IsContainer: isContainer));
            }

            return results;
        }
    }

    private static async Task<string?> GetSoundCloudClientIdAsync(bool allowCache, TimeSpan timeout, CancellationToken ct)
    {
        if (allowCache)
        {
            if (Volatile.Read(ref _soundCloudClientId) is { Length: 32 } cached)
            {
                return cached;
            }

            string? ytDlpCached = TryReadYtDlpSoundCloudClientId();
            if (ytDlpCached is not null)
            {
                Volatile.Write(ref _soundCloudClientId, ytDlpCached);
                return ytDlpCached;
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var pageReq = new HttpRequestMessage(HttpMethod.Get, "https://soundcloud.com");
            pageReq.Headers.UserAgent.ParseAdd(DefaultUserAgent);
            using HttpResponseMessage pageResp = await HttpHelper.Client.SendAsync(pageReq, timeoutCts.Token).ConfigureAwait(false);
            if (!pageResp.IsSuccessStatusCode) return null;

            string html = await pageResp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            MatchCollection matches = SoundCloudAssetRegex.Matches(html);
            for (int i = matches.Count - 1; i >= Math.Max(0, matches.Count - 4); i--)
            {
                using var jsResp = await HttpHelper.Client.GetAsync(matches[i].Value, timeoutCts.Token).ConfigureAwait(false);
                if (!jsResp.IsSuccessStatusCode) continue;

                string js = await jsResp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                Match cidMatch = SoundCloudClientIdRegex.Match(js);
                if (cidMatch.Success)
                {
                    string cid = cidMatch.Groups["id"].Value;
                    Volatile.Write(ref _soundCloudClientId, cid);
                    return cid;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoResolver.GetSoundCloudClientIdAsync");
        }

        return null;
    }

    private static string? TryReadYtDlpSoundCloudClientId()
    {
        try
        {
            string cachePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".cache", "yt-dlp", "soundcloud", "client_id.json");
            if (!File.Exists(cachePath)) return null;

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cachePath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.String)
            {
                string? cid = data.GetString();
                if (cid is { Length: 32 }) return cid;
            }
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoResolver.TryReadYtDlpSoundCloudClientId");
        }

        return null;
    }

    private static async Task<PagedSearchResults> FetchSoundCloudPlaylistPageAsync(long playlistId, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? plJson = await SendSoundCloudGetAsync($"playlists/{playlistId}", SoundCloudApiTimeout, throwOnError: false, ct).ConfigureAwait(false);
        if (plJson is null) return new PagedSearchResults([]);
        (List<OnlineVideoSearchResult> items, List<long> stubs) = ParseSoundCloudPlaylistJson(plJson, seen);
        PagedSearchResults page = await FetchSoundCloudStubBatchAsync(items, stubs, offset: 0, seen, ct).ConfigureAwait(false);
        if (page.Items.Count == 0 && page.LoadMore is null && (stubs.Count > 0 || plJson.Contains("\"SNIP\"", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("All tracks in this collection require SoundCloud Go+.");
        return page;
    }

    private static async Task<PagedSearchResults> FetchSoundCloudStubBatchAsync(
        List<OnlineVideoSearchResult> items,
        List<long> stubs,
        int offset,
        HashSet<string> seen,
        CancellationToken ct)
    {
        do
        {
            int take = Math.Min(stubs.Count - offset, Math.Max(0, 50 - items.Count));
            if (take <= 0) break;
            string csv = string.Join(',', stubs.Skip(offset).Take(take));
            offset += take;
            string? trJson = await SendSoundCloudGetAsync($"tracks?ids={csv}", SoundCloudApiTimeout, throwOnError: false, ct).ConfigureAwait(false);
            if (trJson is not null) items.AddRange(ParseSoundCloudTrackArrayJson(trJson, seen));
        }
        while (items.Count == 0 && offset < stubs.Count);

        Func<CancellationToken, Task<PagedSearchResults>>? loadMore = offset < stubs.Count
            ? nextCt => FetchSoundCloudStubBatchAsync([], stubs, offset, seen, nextCt)
            : null;
        return new PagedSearchResults(items, loadMore);
    }

    internal static (List<OnlineVideoSearchResult> Items, List<long> StubIds) ParseSoundCloudPlaylistJson(string? json, HashSet<string>? seenUrls = null)
    {
        var items = new List<OnlineVideoSearchResult>();
        var stubs = new List<long>();
        if (!TryParseJson(json, out JsonDocument? doc)) return (items, stubs);
        using (doc)
        {
            if (!TryGetProp(doc.RootElement, out JsonElement tracks, "tracks") || tracks.ValueKind != JsonValueKind.Array)
                return (items, stubs);
            seenUrls ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement t in tracks.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                if (ParseSoundCloudItem(t, seenUrls, isContainer: false) is { } track) items.Add(track);
                else if (GetJsonString(t, "title") is null && GetJsonLong(t, "id") is > 0 and var id) stubs.Add(id);
            }
            return (items, stubs);
        }
    }

    internal static List<OnlineVideoSearchResult> ParseSoundCloudTrackArrayJson(string? json, HashSet<string> seenUrls)
    {
        var items = new List<OnlineVideoSearchResult>();
        if (!TryParseJson(json, out JsonDocument? doc)) return items;
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;
            foreach (JsonElement t in doc.RootElement.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.Object && ParseSoundCloudItem(t, seenUrls, isContainer: false) is { } track)
                    items.Add(track);
            }
            return items;
        }
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseSoundCloudApiResultsJson(string? json, bool isContainer = false)
    {
        if (!TryParseJson(json, out JsonDocument? doc)) return [];
        using (doc)
        {
            if (!TryGetProp(doc.RootElement, out JsonElement collection, "collection") || collection.ValueKind != JsonValueKind.Array)
                return [];
            var results = new List<OnlineVideoSearchResult>(collection.GetArrayLength());
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in collection.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && ParseSoundCloudItem(item, seenUrls, isContainer) is { } parsed)
                    results.Add(parsed);
            }
            return results;
        }
    }

    private static OnlineVideoSearchResult? ParseSoundCloudItem(JsonElement item, HashSet<string> seenUrls, bool isContainer)
    {
        long id = GetJsonLong(item, "id");
        if (id <= 0) return null;

        double durationMs = GetJsonDouble(item, "duration");
        if (!isContainer)
        {
            // SoundCloud marks Go+ preview-only tracks with policy "SNIP" or duration < full_duration.
            string? policy = GetJsonString(item, "policy");
            double fullDurationMs = GetJsonDouble(item, "full_duration");
            if (string.Equals(policy, "SNIP", StringComparison.OrdinalIgnoreCase) ||
                (fullDurationMs > 0 && durationMs > 0 && durationMs + 500 < fullDurationMs))
                return null;
        }

        string? title = SanitizeTextOrNull(GetJsonString(item, "title"));
        if (title is null) return null;

        string url = isContainer ? $"https://api.soundcloud.com/playlists/{id}" : $"https://api.soundcloud.com/tracks/{id}";
        if (!seenUrls.Add(url)) return null;

        string? channel = null;
        string? avatarUrl = null;
        if (TryGetProp(item, out JsonElement user, "user"))
        {
            channel = SanitizeTextOrNull(GetJsonString(user, "username"));
            avatarUrl = GetJsonString(user, "avatar_url");
        }

        string? meta = isContainer
            ? (GetJsonLong(item, "track_count") is > 0 and var tc ? $"{tc} {(tc == 1 ? "track" : "tracks")}" : null)
            : FormatViewCount(GetJsonLong(item, "playback_count"));
        return new OnlineVideoSearchResult(
            url,
            title,
            UpgradeSoundCloudArtworkUrl(GetJsonString(item, "artwork_url") ?? avatarUrl),
            !isContainer && durationMs > 0 ? FormatDuration(durationMs / 1000.0) : null,
            channel,
            IsLive: false,
            meta,
            TryFormatIsoRelativeAge(GetJsonString(item, "created_at")),
            IsAudioOnly: true,
            IsContainer: isContainer);
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParsePodcastsSearchJson(string? json, bool showsOnly = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return [];
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("results", out JsonElement items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<OnlineVideoSearchResult>(items.GetArrayLength());
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                long collectionId = GetJsonLong(item, "collectionId");
                string? rawThumb = GetJsonString(item, "artworkUrl600") ?? GetJsonString(item, "artworkUrl100");
                string? thumbnailUrl = TryParseHttpUri(NormalizeThumbnailUrl(rawThumb), out string validThumb, out _)
                    ? validThumb
                    : null;

                if (showsOnly)
                {
                    if (collectionId <= 0) continue;
                    string showUrl = $"https://podcasts.apple.com/podcast/id{collectionId.ToString(CultureInfo.InvariantCulture)}";
                    if (!seenUrls.Add(showUrl)) continue;
                    string? showTitle = SanitizeTextOrNull(GetJsonString(item, "collectionName") ?? GetJsonString(item, "trackName"));
                    if (showTitle is null) continue;
                    long trackCount = GetJsonLong(item, "trackCount");
                    results.Add(new OnlineVideoSearchResult(
                        showUrl,
                        showTitle,
                        thumbnailUrl,
                        Duration: null,
                        showTitle,
                        IsLive: false,
                        ViewCount: trackCount > 0 ? string.Create(CultureInfo.InvariantCulture, $"{trackCount} eps") : null,
                        UploadedAgo: SanitizeTextOrNull(GetJsonString(item, "artistName")),
                        IsAudioOnly: true,
                        PodcastCollectionId: collectionId));
                    continue;
                }

                if (!TryParseHttpUri(GetJsonString(item, "episodeUrl"), out string episodeUrl, out _)) continue;
                if (!seenUrls.Add(episodeUrl)) continue;

                string? title = SanitizeTextOrNull(GetJsonString(item, "trackName"));
                if (title is null) continue;

                string? channel = SanitizeTextOrNull(GetJsonString(item, "collectionName"))
                    ?? SanitizeTextOrNull(GetJsonString(item, "artistName"));

                long durationMs = GetJsonLong(item, "trackTimeMillis");
                string? duration = durationMs > 0 ? FormatDuration(durationMs / 1000.0) : null;

                string? uploadedAgo = DateTimeOffset.TryParse(
                    GetJsonString(item, "releaseDate"),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset releasedAt)
                    ? FormatRelativeAge(releasedAt.ToUnixTimeSeconds())
                    : null;

                long trackId = GetJsonLong(item, "trackId");
                results.Add(new OnlineVideoSearchResult(
                    episodeUrl,
                    title,
                    thumbnailUrl,
                    duration,
                    channel,
                    IsLive: false,
                    ViewCount: null,
                    uploadedAgo,
                    IsAudioOnly: true,
                    PodcastCollectionId: collectionId > 0 ? collectionId : null,
                    PodcastEpisodeId: trackId > 0 ? trackId : null));
            }

            return results;
        }
    }

    private static async Task<IReadOnlyList<OnlineVideoSearchResult>> SearchKickClipsAsync(string channelSlug, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SoundCloudApiTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://kick.com/api/v2/channels/{Uri.EscapeDataString(channelSlug)}/clips?sort=view");
        request.Headers.UserAgent.ParseAdd(DefaultUserAgent);

        using HttpResponseMessage response = await HttpHelper.Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Couldn't load Kick clips right now. Try again.");
        }

        return ParseKickClipsJson(await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false), channelSlug);
    }

    internal static IReadOnlyList<OnlineVideoSearchResult> ParseKickClipsJson(string? json, string channelSlug)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return []; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("clips", out JsonElement clips) ||
                clips.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<OnlineVideoSearchResult>(clips.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement clip in clips.EnumerateArray())
            {
                if (clip.ValueKind != JsonValueKind.Object) continue;
                string? rawUrl = GetJsonString(clip, "clip_url") ?? GetJsonString(clip, "video_url");
                if (!TryParseHttpUri(rawUrl, out string clipUrl, out _) || !seen.Add(clipUrl)) continue;
                string? title = SanitizeTextOrNull(GetJsonString(clip, "title"));
                if (title is null) continue;
                string? thumb = TryParseHttpUri(NormalizeThumbnailUrl(GetJsonString(clip, "thumbnail_url")), out string validThumb, out _)
                    ? validThumb
                    : null;
                string? uploadedAgo = DateTimeOffset.TryParse(
                    GetJsonString(clip, "created_at"),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset createdAt)
                    ? FormatRelativeAge(createdAt.ToUnixTimeSeconds())
                    : null;

                results.Add(new OnlineVideoSearchResult(
                    clipUrl,
                    title,
                    thumb,
                    FormatDuration(GetJsonDouble(clip, "duration")),
                    channelSlug,
                    IsLive: false,
                    FormatViewCount(GetJsonLong(clip, "views")),
                    uploadedAgo,
                    IsAudioOnly: false));
            }
            return results;
        }
    }

    private static string? UpgradeSoundCloudArtworkUrl(string? url)
    {
        if (!TryParseHttpUri(NormalizeThumbnailUrl(url), out string validUrl, out _))
        {
            return null;
        }

        return validUrl.Replace("-large.", "-t500x500.", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryFormatIsoRelativeAge(string? isoTimestamp) =>
        DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto)
            ? FormatRelativeAge(dto.ToUnixTimeSeconds())
            : null;

    internal static OnlineVideoSearchResult? ParseSearchResultLine(
        string? jsonLine,
        HashSet<string> seenUrls,
        OnlineVideoSearchSource source = OnlineVideoSearchSource.YouTube)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonLine);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            return TryParseSearchEntry(doc.RootElement, seenUrls, out OnlineVideoSearchResult? result, source)
                ? result
                : null;
        }
    }

    private static bool TryParseSearchEntry(
        JsonElement entry,
        HashSet<string> seenUrls,
        out OnlineVideoSearchResult? result,
        OnlineVideoSearchSource source)
    {
        result = null;
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? entryType = GetJsonString(entry, "_type");
        if (entryType is not null &&
            !string.Equals(entryType, "url", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(entryType, "url_transparent", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(entryType, "video", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? ieKey = GetJsonString(entry, "ie_key");
        if (ieKey is not null && !IsAllowedSearchExtractor(ieKey, source))
        {
            return false;
        }

        string? rawTitle = GetJsonString(entry, "title", normalizeNaNone: true);
        if (string.IsNullOrWhiteSpace(rawTitle) ||
            string.Equals(rawTitle, "[Private video]", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawTitle, "[Deleted video]", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? liveStatus = GetJsonString(entry, "live_status", normalizeNaNone: true);
        if (string.Equals(liveStatus, "is_upcoming", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? videoUrl = ResolveSearchEntryUrl(entry, out string? videoId, source);
        if (videoUrl is null || !seenUrls.Add(videoUrl))
        {
            return false;
        }

        string title = SanitizeTitle(rawTitle);
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        bool isLive = GetJsonBool(entry, "is_live") ||
                      string.Equals(liveStatus, "is_live", StringComparison.OrdinalIgnoreCase);
        string? duration = isLive
            ? null
            : GetJsonString(entry, "duration_string", normalizeNaNone: true) ?? FormatDuration(GetJsonDouble(entry, "duration"));
        string? rawChannel = GetJsonString(entry, "channel", normalizeNaNone: true) ??
                             GetJsonString(entry, "uploader", normalizeNaNone: true) ??
                             (IsChannelSearchSource(source) ? GetJsonString(entry, "playlist_id", normalizeNaNone: true) : null);
        string? channel = SanitizeTextOrNull(rawChannel);
        string? thumbnailUrl = SelectSearchThumbnailUrl(entry, videoId, source);
        string? viewCount = FormatViewCount(GetJsonLong(entry, "view_count"));
        string? uploadedAgo = isLive ? null : FormatRelativeAge(GetJsonDouble(entry, "timestamp"));

        result = new OnlineVideoSearchResult(
            videoUrl,
            title,
            thumbnailUrl,
            duration,
            channel,
            isLive,
            viewCount,
            uploadedAgo,
            IsAudioOnly: false);
        return true;
    }

    private static void KillProcessTree(Process process) =>
        Safe.TryIgnore(() => process.Kill(entireProcessTree: true), "OnlineVideoResolver.KillProcess");

    private static string? ResolveSearchEntryUrl(
        JsonElement entry,
        out string? videoId,
        OnlineVideoSearchSource source)
    {
        videoId = null;
        string? rawUrl = GetJsonString(entry, "url", normalizeNaNone: true);
        string? rawId = GetJsonString(entry, "id", normalizeNaNone: true);
        if (IsSafeVideoId(rawId))
        {
            videoId = rawId;
        }

        return TryParseHttpUri(rawUrl, out string validUrl, out _)
            ? (source == OnlineVideoSearchSource.Kick ? StripSmuggleFragment(validUrl) : validUrl)
            : null;
    }

    private static bool IsAllowedSearchExtractor(string ieKey, OnlineVideoSearchSource source) => source switch
    {
        OnlineVideoSearchSource.Twitch =>
            string.Equals(ieKey, "TwitchVod", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ieKey, "TwitchStream", StringComparison.OrdinalIgnoreCase),
        OnlineVideoSearchSource.Kick =>
            string.Equals(ieKey, "KickVOD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ieKey, "KickLive", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string StripSmuggleFragment(string url)
    {
        int idx = url.IndexOf("#__youtubedl_smuggle=", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? url[..idx] : url;
    }

    private static string? SelectSearchThumbnailUrl(
        JsonElement entry,
        string? videoId,
        OnlineVideoSearchSource source = OnlineVideoSearchSource.YouTube)
    {
        string? bestMidUrl = null;
        int bestMidWidth = int.MaxValue;
        string? bestFallbackUrl = null;
        int bestFallbackWidth = -1;

        if (entry.TryGetProperty("thumbnails", out JsonElement thumbs) && thumbs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement thumb in thumbs.EnumerateArray())
            {
                if (thumb.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryParseHttpUri(NormalizeThumbnailUrl(GetJsonString(thumb, "url")), out string thumbUrl, out _) ||
                    IsUnwantedSearchThumbnail(thumbUrl))
                {
                    continue;
                }

                int width = GetJsonInt(thumb, "width");
                if (width >= 320 && width < bestMidWidth)
                {
                    bestMidWidth = width;
                    bestMidUrl = thumbUrl;
                }

                if (width > bestFallbackWidth)
                {
                    bestFallbackWidth = width;
                    bestFallbackUrl = thumbUrl;
                }
            }
        }

        if (bestMidUrl is not null)
        {
            return bestMidUrl;
        }

        if (bestFallbackUrl is not null)
        {
            return bestFallbackUrl;
        }

        if (TryParseHttpUri(NormalizeThumbnailUrl(GetJsonString(entry, "thumbnail", normalizeNaNone: true)), out string topLevelThumb, out _) &&
            !IsUnwantedSearchThumbnail(topLevelThumb))
        {
            return topLevelThumb;
        }

        return source == OnlineVideoSearchSource.YouTube && !string.IsNullOrWhiteSpace(videoId)
            ? $"https://i.ytimg.com/vi/{videoId}/mqdefault.jpg"
            : null;
    }

    internal static string? NormalizeThumbnailUrl(string? url) =>
        url is not null && url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

    private static bool IsUnwantedSearchThumbnail(string url) =>
        url.Contains(".webp", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/vi_webp/", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/hqdefault.jpg", StringComparison.OrdinalIgnoreCase);

    internal static DateTime? TryExtractUrlExpiryUtc(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        ReadOnlySpan<char> span = url.AsSpan();
        int hashIdx = span.IndexOf('#');
        if (hashIdx >= 0)
        {
            span = span[..hashIdx];
        }

        long earliest = long.MaxValue;
        if (TryReadNumericToken(span, "?expire=", out long ts) ||
            TryReadNumericToken(span, "&expire=", out ts) ||
            TryReadNumericToken(span, "/expire/", out ts))
        {
            ConsiderEpoch(ts, ref earliest);
        }

        if (TryReadNumericToken(span, "?expires=", out long expiresTs) ||
            TryReadNumericToken(span, "&expires=", out expiresTs))
        {
            ConsiderEpoch(expiresTs, ref earliest);
        }

        if (TryReadCloudFrontPolicyExpiry(span, out long policyTs))
        {
            ConsiderEpoch(policyTs, ref earliest);
        }

        return earliest != long.MaxValue
            ? DateTimeOffset.FromUnixTimeSeconds(earliest).UtcDateTime
            : null;
    }

    private static void ConsiderEpoch(long ts, ref long earliest)
    {
        if (ts is >= 946684800L and <= 4102444800L && ts < earliest) // 2000-01-01..2100-01-01 UTC
        {
            earliest = ts;
        }
    }

    private static bool TryReadCloudFrontPolicyExpiry(ReadOnlySpan<char> span, out long earliestEpoch)
    {
        earliestEpoch = long.MaxValue;
        int rel = span.IndexOf("?Policy=", StringComparison.OrdinalIgnoreCase);
        if (rel < 0)
        {
            rel = span.IndexOf("&Policy=", StringComparison.OrdinalIgnoreCase);
        }
        if (rel < 0) return false;

        ReadOnlySpan<char> raw = span[(rel + 8)..];
        int end = raw.IndexOf('&');
        if (end >= 0) raw = raw[..end];
        if (raw.Length == 0 || raw.Length > 4096) return false;

        int pad = (4 - (raw.Length % 4)) % 4;
        string b64 = string.Create(raw.Length + pad, raw.ToString(), static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = src[i] switch { '-' => '+', '_' => '=', '~' => '/', var c => c };
            }
            dst[src.Length..].Fill('=');
        });

        try
        {
            byte[] jsonBytes = Convert.FromBase64String(b64);
            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("Statement", out JsonElement statements) ||
                statements.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (JsonElement stmt in statements.EnumerateArray())
            {
                if (stmt.TryGetProperty("Condition", out JsonElement cond) &&
                    cond.TryGetProperty("DateLessThan", out JsonElement dateLess) &&
                    dateLess.TryGetProperty("AWS:EpochTime", out JsonElement epoch) &&
                    epoch.TryGetInt64(out long ts))
                {
                    ConsiderEpoch(ts, ref earliestEpoch);
                }
            }
            return earliestEpoch != long.MaxValue;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    private static bool TryReadNumericToken(ReadOnlySpan<char> span, ReadOnlySpan<char> marker, out long value)
    {
        value = 0;
        int start = 0;
        while (start < span.Length)
        {
            int rel = span[start..].IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (rel < 0)
            {
                return false;
            }

            int valueStart = start + rel + marker.Length;
            int len = 0;
            while (valueStart + len < span.Length && char.IsAsciiDigit(span[valueStart + len]))
            {
                len++;
            }

            if (len > 0)
            {
                bool validEnd = valueStart + len == span.Length ||
                                span[valueStart + len] is '&' or '/' or '?';
                if (validEnd && long.TryParse(span.Slice(valueStart, len), NumberStyles.None, CultureInfo.InvariantCulture, out value))
                {
                    return true;
                }
            }

            start = valueStart;
        }

        return false;
    }

    private static DateTime? ComputeCacheExpiryUtc(ParsedVideoPackage package, DateTime nowUtc)
    {
        DateTime? earliest = TryExtractUrlExpiryUtc(package.AudioStreamUrl);
        foreach (ResolvedVideoQuality q in package.Qualities)
        {
            if (TryExtractUrlExpiryUtc(q.StreamUrl) is { } qExpiry &&
                (earliest is null || qExpiry < earliest.Value))
            {
                earliest = qExpiry;
            }
        }

        if (earliest is null)
        {
            return nowUtc.Add(CacheTtl);
        }

        DateTime buffered = earliest.Value - ExpireSafetyBuffer;
        if (buffered <= nowUtc)
        {
            return null;
        }

        DateTime maxAllowed = nowUtc.Add(MaxCacheTtl);
        return buffered < maxAllowed ? buffered : maxAllowed;
    }

    internal static bool IsBotCheckError(string? stderr) =>
        !string.IsNullOrWhiteSpace(stderr) &&
        (stderr.Contains("not a bot", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("Sign in to confirm you", StringComparison.OrdinalIgnoreCase));

    private static bool ShouldRetryWithDefaultClient(string? stderr) =>
        !IsBotCheckError(stderr) &&
        (string.IsNullOrWhiteSpace(stderr) ||
         string.Equals(FormatResolveError(stderr), DefaultResolveErrorMessage, StringComparison.Ordinal));

    private bool ShouldUseDefaultClient(string canonicalUrl)
    {
        if (!_preferDefaultClientUntilUtc.TryGetValue(canonicalUrl, out DateTime until)) return false;
        if (DateTime.UtcNow < until) return true;
        _preferDefaultClientUntilUtc.TryRemove(canonicalUrl, out _);
        return false;
    }

    public void PreferDefaultClientFallback(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        string canonical = CanonicalizeInputUrl(url.Trim());
        if (!IsYouTubeUrl(canonical))
        {
            return;
        }

        _preferDefaultClientUntilUtc[canonical] = DateTime.UtcNow.Add(DefaultClientFallbackTtl);
    }

    public void Invalidate(string? url = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            Interlocked.Exchange(ref _cacheLoaded, 1);
            _cache.Clear();
            SaveDiskCache();
            return;
        }

        EnsureDiskCacheLoaded();
        _cache.TryRemove(CanonicalizeInputUrl(url.Trim()), out _);
        SaveDiskCache();
    }

    private void EnsureDiskCacheLoaded()
    {
        if (string.IsNullOrEmpty(_cacheFilePath) || Interlocked.CompareExchange(ref _cacheLoaded, 1, 0) != 0)
        {
            return;
        }

        Safe.TryIgnore(() =>
        {
            lock (_cacheFileLock)
            {
                if (!File.Exists(_cacheFilePath))
                {
                    return;
                }

                string json = File.ReadAllText(_cacheFilePath);
                List<PersistedCacheEntry>? entries = JsonSerializer.Deserialize<List<PersistedCacheEntry>>(json);
                if (entries is null)
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;
                foreach (PersistedCacheEntry entry in entries)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Url) &&
                        entry.ExpiresAtUtc > now &&
                        entry.Package?.Qualities is { Count: > 0 })
                    {
                        _cache.TryAdd(entry.Url, new CacheEntry(entry.Package, entry.ExpiresAtUtc));
                    }
                }
            }
        }, "OnlineVideoResolver.LoadDiskCache");
    }

    private void SaveDiskCache()
    {
        if (string.IsNullOrEmpty(_cacheFilePath))
        {
            return;
        }

        Safe.TryIgnore(() =>
        {
            lock (_cacheFileLock)
            {
                DateTime now = DateTime.UtcNow;
                var live = new List<PersistedCacheEntry>();
                foreach (KeyValuePair<string, CacheEntry> pair in _cache)
                {
                    if (pair.Value.ExpiresAtUtc > now)
                    {
                        live.Add(new PersistedCacheEntry(pair.Key, pair.Value.Package, pair.Value.ExpiresAtUtc));
                    }
                }

                if (live.Count == 0)
                {
                    if (File.Exists(_cacheFilePath))
                    {
                        File.Delete(_cacheFilePath);
                    }

                    return;
                }

                string? dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tempPath = _cacheFilePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(live));
                File.Move(tempPath, _cacheFilePath, overwrite: true);
            }
        }, "OnlineVideoResolver.SaveDiskCache");
    }

    public static bool NeedsHeaderProxy(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return false;
        }

        foreach (string key in headers.Keys)
        {
            if (string.Equals(key, "Referer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Origin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string CanonicalizeInputUrl(string url)
    {
        if (!TryParseHttpUri(url, out _, out Uri? uri))
        {
            return url;
        }

        string host = uri!.Host;
        bool isBilibiliCn =
            string.Equals(host, "bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "www.bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "m.bilibili.com", StringComparison.OrdinalIgnoreCase);

        if (!isBilibiliCn)
        {
            return url;
        }

        bool hostChanged = !string.Equals(host, "www.bilibili.com", StringComparison.Ordinal);
        string path = uri.AbsolutePath;
        string newPath = path;

        int videoIdx = path.IndexOf("/video/", StringComparison.OrdinalIgnoreCase);
        if (videoIdx > 1 &&
            path.IndexOf('/', 1, videoIdx - 1) < 0 &&
            IsLocaleSegment(path.AsSpan(1, videoIdx - 1)))
        {
            newPath = path[videoIdx..];
        }

        if (!hostChanged && string.Equals(newPath, path, StringComparison.Ordinal))
        {
            return url;
        }

        var builder = new UriBuilder(uri)
        {
            Host = "www.bilibili.com",
            Path = newPath
        };
        return builder.Uri.AbsoluteUri;
    }

    private static bool IsLocaleSegment(ReadOnlySpan<char> segment)
    {
        int dashIndex = segment.IndexOf('-');
        if (dashIndex < 0)
        {
            return segment.Length == 2 && IsAsciiLetters(segment);
        }

        ReadOnlySpan<char> primary = segment[..dashIndex];
        ReadOnlySpan<char> subtag = segment[(dashIndex + 1)..];
        return primary.Length == 2 &&
               subtag.Length is >= 2 and <= 4 &&
               IsAsciiLetters(primary) &&
               IsAsciiLetters(subtag);
    }

    private static bool IsAsciiLetters(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (!char.IsAsciiLetter(c))
            {
                return false;
            }
        }

        return true;
    }

    public void TryScheduleSelfUpdateIfDue(AppSettings settings, Action? onUpdated = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!HasHelperBinary())
        {
            return;
        }

        if (settings.YtDlpLastUpdatedUtc.HasValue &&
            DateTime.UtcNow - settings.YtDlpLastUpdatedUtc.Value < SelfUpdateInterval)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _selfUpdateInFlight, 1, 0) != 0)
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                if (!HasHelperBinary())
                {
                    return;
                }

                await InstallYtDlpFromReleaseAsync(GetDownloadHttpClient(), CancellationToken.None).ConfigureAwait(false);
                VideoWallpaperLog.Info("Helper", "Update", $"yt-dlp updated from {YtDlpWinZipName}");
                settings.YtDlpLastUpdatedUtc = DateTime.UtcNow;
                if (onUpdated is not null)
                {
                    Safe.Try(() => onUpdated.Invoke(), "OnlineVideoResolver.SelfUpdateCallback");
                }
                else
                {
                    StorageService.SaveSettings(settings);
                }
            }
            catch (Exception ex)
            {
                VideoWallpaperLog.Error(ex, "OnlineVideoResolver.SelfUpdate", "Helper", "Update", "yt-dlp update failed");
            }
            finally
            {
                Interlocked.Exchange(ref _selfUpdateInFlight, 0);
            }
        }).FireAndForget("OnlineVideoResolver.SelfUpdate");
    }

    private static async Task EnsureHelperAsync(Action<string>? statusCallback, CancellationToken ct)
    {
        if (HasHelperBinary() && HasQuickJsBinary())
        {
            return;
        }

        await _helperGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!HasHelperBinary())
            {
                statusCallback?.Invoke("Setting up...");
                VideoWallpaperLog.Info("Helper", "Download", $"{YtDlpWinZipName} missing; downloading latest release");
                await InstallYtDlpFromReleaseAsync(GetDownloadHttpClient(), ct).ConfigureAwait(false);
                VideoWallpaperLog.Info("Helper", "Ready", $"yt-dlp verified at {AppPaths.YtDlpExePath}");
            }

            if (!HasQuickJsBinary())
            {
                await TryEnsureQuickJsAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _helperGate.Release();
        }
    }

    private static async Task InstallYtDlpFromReleaseAsync(HttpClient client, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string id = Guid.NewGuid().ToString("N");
        string tempZip = Path.Combine(AppPaths.ToolsDir, $"yt-dlp_win.{id}.tmp.zip");
        string tempSums = Path.Combine(AppPaths.ToolsDir, $"SHA2-256SUMS.{id}.tmp");

        try
        {
            await DownloadToFileAsync(client, YtDlpReleaseBaseUrl + YtDlpWinZipName, tempZip, ct).ConfigureAwait(false);
            await DownloadToFileAsync(client, YtDlpReleaseBaseUrl + "SHA2-256SUMS", tempSums, ct).ConfigureAwait(false);

            string sums = await File.ReadAllTextAsync(tempSums, ct).ConfigureAwait(false);
            if (!VerifySha256Sums(sums, tempZip, YtDlpWinZipName))
            {
                VideoWallpaperLog.Error(null, "OnlineVideoResolver.InstallYtDlpFromReleaseAsync", "Helper", "Verify", $"{YtDlpWinZipName} SHA-256 verification failed");
                throw new InvalidOperationException("yt-dlp download failed checksum verification.");
            }

            string legacyExePath = Path.Combine(AppPaths.ToolsDir, "yt-dlp.exe");
            ExtractAndInstallYtDlp(tempZip, AppPaths.YtDlpDir, legacyExePath);
        }
        finally
        {
            Safe.TryIgnore(() => { if (File.Exists(tempZip)) File.Delete(tempZip); }, "OnlineVideoResolver.DeleteTempZip");
            Safe.TryIgnore(() => { if (File.Exists(tempSums)) File.Delete(tempSums); }, "OnlineVideoResolver.DeleteTempSums");
        }
    }

    internal static void ExtractAndInstallYtDlp(string zipPath, string targetDir, string? legacyExePath = null)
    {
        string parentDir = Path.GetDirectoryName(targetDir) ?? AppPaths.ToolsDir;
        Directory.CreateDirectory(parentDir);

        string id = Guid.NewGuid().ToString("N");
        string stageDir = Path.Combine(parentDir, $"yt-dlp.{id}.stage");
        string backupDir = Path.Combine(parentDir, $"yt-dlp.{id}.bak");

        try
        {
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
            string stagedExe = Path.Combine(stageDir, "yt-dlp.exe");
            string stagedInternal = Path.Combine(stageDir, "_internal");
            if (!File.Exists(stagedExe) || !Directory.Exists(stagedInternal))
            {
                throw new InvalidOperationException("Downloaded yt-dlp package is missing required files.");
            }

            bool movedOld = false;
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupDir);
                movedOld = true;
            }

            try
            {
                Directory.Move(stageDir, targetDir);
            }
            catch
            {
                if (movedOld && !Directory.Exists(targetDir) && Directory.Exists(backupDir))
                {
                    Safe.TryIgnore(() => Directory.Move(backupDir, targetDir), "OnlineVideoResolver.RollbackYtDlpDir");
                }
                throw;
            }

            if (!string.IsNullOrEmpty(legacyExePath))
            {
                Safe.TryIgnore(() => { if (File.Exists(legacyExePath)) File.Delete(legacyExePath); }, "OnlineVideoResolver.DeleteLegacyYtDlpExe");
            }
        }
        finally
        {
            Safe.TryIgnore(() => { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }, "OnlineVideoResolver.DeleteStageDir");
            Safe.TryIgnore(() => { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true); }, "OnlineVideoResolver.DeleteBackupDir");
        }
    }

    private static async Task TryEnsureQuickJsAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string tempQjs = Path.Combine(AppPaths.ToolsDir, $"qjs.exe.{Guid.NewGuid():N}.tmp");
        try
        {
            VideoWallpaperLog.Info("Helper", "Download", "qjs.exe missing; downloading quickjs-ng v0.18.0");
            HttpClient client = GetDownloadHttpClient();
            await DownloadToFileAsync(client, QuickJsReleaseUrl, tempQjs, ct).ConfigureAwait(false);
            if (!VerifyFileSha256(tempQjs, QuickJsExpectedSha256))
            {
                VideoWallpaperLog.Warn("Helper", "Verify", "qjs.exe SHA-256 verification failed; skipping QuickJS setup");
                return;
            }

            File.Move(tempQjs, AppPaths.QuickJsExePath, overwrite: true);
            VideoWallpaperLog.Info("Helper", "Ready", $"qjs.exe verified at {AppPaths.QuickJsExePath}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Warn("Helper", "Download", $"qjs.exe download skipped: {ex.Message}");
        }
        finally
        {
            Safe.TryIgnore(() => { if (File.Exists(tempQjs)) File.Delete(tempQjs); }, "OnlineVideoResolver.DeleteTempQjs");
        }
    }

    private static HttpClient GetDownloadHttpClient()
    {
        // HttpHelper.Client uses a 30s timeout; switch to 120s client unless a test client is active.
        HttpClient shared = HttpHelper.Client;
        bool isDefault = shared.Timeout == TimeSpan.FromSeconds(30) &&
                         shared.DefaultRequestHeaders.UserAgent.ToString().Contains("MetroHub/2.0", StringComparison.Ordinal);
        return isDefault ? _downloadClient : shared;
    }

    private static async Task DownloadToFileAsync(HttpClient client, string url, string destinationPath, CancellationToken ct)
    {
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await responseStream.CopyToAsync(fileStream, ct).ConfigureAwait(false);
    }

    private static readonly EnvironmentVariableTarget[] EnvTargets =
    [
        EnvironmentVariableTarget.Process,
        EnvironmentVariableTarget.User,
        EnvironmentVariableTarget.Machine
    ];

    private static readonly (string EnvVar, string RelativePath)[] KnownNodePaths =
    [
        ("ProgramFiles", @"nodejs\node.exe"), ("ProgramFiles(x86)", @"nodejs\node.exe"),
        ("LOCALAPPDATA", @"Programs\nodejs\node.exe"), ("NVM_SYMLINK", "node.exe"),
        ("FNM_DIR", @"aliases\default\node.exe"), ("APPDATA", @"fnm\aliases\default\node.exe"),
        ("VOLTA_HOME", @"bin\node.exe"), ("LOCALAPPDATA", @"Volta\bin\node.exe"), ("ProgramFiles", @"Volta\node.exe"),
        ("LOCALAPPDATA", @"mise\shims\node.exe"),
        ("SCOOP", @"shims\node.exe"), ("USERPROFILE", @"scoop\shims\node.exe"), ("ProgramData", @"scoop\shims\node.exe"),
        ("ChocolateyInstall", @"bin\node.exe"), ("ProgramData", @"chocolatey\bin\node.exe"),
        ("LOCALAPPDATA", @"Microsoft\WinGet\Links\node.exe"), ("ProgramFiles", @"WinGet\Links\node.exe"),
        ("LOCALAPPDATA", @"nvs\default\node.exe")
    ];

    private static readonly (string EnvVar, string? VersionsSubdir, string NodeSubpath)[] NodeVersionRoots =
    [
        ("FNM_DIR", "node-versions", @"installation\node.exe"),
        ("APPDATA", @"fnm\node-versions", @"installation\node.exe"),
        ("NVM_HOME", null, "node.exe"),
        ("APPDATA", "nvm", "node.exe"),
        ("LOCALAPPDATA", "nvm", "node.exe")
    ];

    private ProcessStartInfo BuildResolveStartInfo(string url, bool useDefaultClient = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AppPaths.YtDlpExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        if (ShouldFetchFirstPlaylistItem(url))
        {
            psi.ArgumentList.Add("--playlist-items");
            psi.ArgumentList.Add("1");
        }
        else
        {
            psi.ArgumentList.Add("--no-playlist");
        }
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--ignore-config");
        if (IsYouTubeUrl(url))
        {
            psi.ArgumentList.Add("--extractor-arg");
            psi.ArgumentList.Add(useDefaultClient
                ? "youtube:formats=incomplete"
                : "youtube:player_client=visionos;formats=incomplete");
            if (useDefaultClient)
            {
                string? nodePath = ResolveNodePath();
                bool hasQjs = HasQuickJsBinary();
                if (nodePath is not null || hasQjs)
                {
                    psi.ArgumentList.Add("--no-js-runtimes");
                    if (nodePath is not null)
                    {
                        psi.ArgumentList.Add("--js-runtimes");
                        psi.ArgumentList.Add($"node:{nodePath}");
                    }
                    if (hasQjs)
                    {
                        psi.ArgumentList.Add("--js-runtimes");
                        psi.ArgumentList.Add($"quickjs:{AppPaths.QuickJsExePath}");
                    }
                }
            }
            else
            {
                psi.ArgumentList.Add("--no-js-runtimes");
            }
        }
        psi.ArgumentList.Add("--dump-single-json");
        psi.ArgumentList.Add(url);
        return psi;
    }

    private string? ResolveNodePath()
    {
        if (_nodePathFinder is not null) return _nodePathFinder();

        string? cached = Volatile.Read(ref _cachedNodePath);
        if (cached is not null && IsAcceptableNodeBinary(cached)) return cached;

        string? found = FindNodeExecutable();
        Volatile.Write(ref _cachedNodePath, found);
        if (found is not null && !string.Equals(cached, found, StringComparison.OrdinalIgnoreCase))
        {
            VideoWallpaperLog.Info("Resolve", "JsRuntime", $"node={found}");
        }
        return found;
    }

    internal static string? FindNodeExecutable()
    {
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EnvironmentVariableTarget target in EnvTargets)
        {
            string? pathVar = Safe.Try(() => Environment.GetEnvironmentVariable("PATH", target), fallback: null, "OnlineVideoResolver.GetPath");
            if (string.IsNullOrWhiteSpace(pathVar)) continue;

            foreach (string rawDir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (dir.Length > 0 && seenDirs.Add(dir) && Path.Combine(dir, "node.exe") is string c && IsAcceptableNodeBinary(c))
                    return c;
            }
        }

        foreach ((string envVar, string relPath) in KnownNodePaths)
        {
            if (GetEnvVar(envVar) is string root && Path.Combine(root, relPath) is string c && IsAcceptableNodeBinary(c))
                return c;
        }

        (Version Version, string ExePath)? best = null;
        foreach ((string envVar, string? sub, string nodeSubpath) in NodeVersionRoots)
        {
            if (GetEnvVar(envVar) is not string root) continue;
            string versionsDir = string.IsNullOrEmpty(sub) ? root : Path.Combine(root, sub);
            if (FindHighestSemverNode(versionsDir, nodeSubpath) is { } match && (best is null || match.Version > best.Value.Version))
                best = match;
        }
        return best?.ExePath;
    }

    internal static (Version Version, string ExePath)? FindHighestSemverNode(string versionsDir, string nodeSubpath)
    {
        IEnumerable<string>? dirs = Directory.Exists(versionsDir)
            ? Safe.Try(() => Directory.EnumerateDirectories(versionsDir, "v*"), fallback: null, "OnlineVideoResolver.EnumerateNodeVersions")
            : null;
        if (dirs is null) return null;

        (Version Version, string ExePath)? best = null;
        foreach (string dir in dirs)
        {
            string name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name) || (name[0] != 'v' && name[0] != 'V')) continue;
            ReadOnlySpan<char> verSpan = name.AsSpan(1);
            if (verSpan.IndexOfAny('-', '+') is int dash && dash >= 0) verSpan = verSpan[..dash];
            if (!Version.TryParse(verSpan, out Version? ver) || ver is null) continue;

            string candidate = Path.Combine(dir, nodeSubpath);
            if (IsAcceptableNodeBinary(candidate) && (best is null || ver > best.Value.Version))
                best = (ver, candidate);
        }
        return best;
    }

    private static bool IsAcceptableNodeBinary(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

        // Skip old official Node.js (< v22) so yt-dlp doesn't reject it before checking newer Tier 2/3 installs.
        FileVersionInfo? info = Safe.Try(() => FileVersionInfo.GetVersionInfo(path), fallback: null, "OnlineVideoResolver.NodeVersionInfo");
        return info is null ||
               !string.Equals(info.ProductName, "Node.js", StringComparison.OrdinalIgnoreCase) ||
               info.FileMajorPart is 0 or >= 22;
    }

    private static string? GetEnvVar(string name)
    {
        foreach (EnvironmentVariableTarget target in EnvTargets)
        {
            string? val = Safe.Try(() => Environment.GetEnvironmentVariable(name, target), fallback: null, "OnlineVideoResolver.GetEnv");
            if (!string.IsNullOrWhiteSpace(val)) return val.Trim().Trim('"');
        }
        return null;
    }

    internal static bool IsYouTubeUrl(string url)
    {
        if (!TryParseHttpUri(url, out _, out Uri? uri))
        {
            return false;
        }

        string host = uri!.Host;
        return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo psi,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using Process process = await Task.Run(() => Process.Start(psi), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Failed to start yt-dlp process.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException ex)
        {
            Safe.TryIgnore(() => process.Kill(entireProcessTree: true), "OnlineVideoResolver.KillProcess");
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException("Online video resolution timed out.", ex);
        }
    }

    private static bool ShouldFetchFirstPlaylistItem(string url) =>
        (IsBandcampSource(null, url) && !url.Contains("/track/", StringComparison.OrdinalIgnoreCase)) ||
        (IsSoundCloudSource(null, url) && url.Contains("/sets/", StringComparison.OrdinalIgnoreCase)) ||
        (IsYouTubeMusicSource(url) &&
         (url.Contains("/playlist", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/browse/", StringComparison.OrdinalIgnoreCase)));

    internal static bool IsDirectMediaUrl(string? url) => TryGetDirectMedia(url, out _, out _);

    private static bool TryGetDirectMedia(string? url, out string extension, out bool isAudioOnly)
    {
        extension = string.Empty;
        isAudioOnly = false;
        if (!TryParseHttpUri(url, out _, out Uri? uri))
        {
            return false;
        }

        string path = uri!.AbsolutePath;
        foreach (string ext in DirectVideoExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                extension = ext;
                return true;
            }
        }

        foreach (string ext in DirectAudioExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                extension = ext;
                isAudioOnly = true;
                return true;
            }
        }

        return false;
    }

    internal static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;

        string normalized = Safe.Try(
            () => title.Normalize(NormalizationForm.FormKC),
            fallback: title,
            "OnlineVideoResolver.NormalizeTitle");

        var sb = new StringBuilder(normalized.Length);
        Span<char> utf16 = stackalloc char[2];
        bool prevSpace = true;

        foreach (Rune rune in normalized.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            if (IsSkippedTitleRune(rune))
            {
                continue;
            }

            int written = rune.EncodeToUtf16(utf16);
            sb.Append(utf16[..written]);
            prevSpace = false;
        }

        int len = sb.Length;
        while (len > 0 && sb[len - 1] == ' ')
        {
            len--;
        }

        return len == 0 ? title.Trim() : sb.ToString(0, len);
    }

    internal static string? SanitizeTextOrNull(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string sanitized = SanitizeTitle(text);
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }

    private static bool IsSkippedTitleRune(Rune rune)
    {
        int cp = rune.Value;
        if (cp is 0x200B or 0x200D or 0x20E3 or 0xFE0E or 0xFE0F ||
            (cp >= 0x1F3FB && cp <= 0x1F3FF) ||
            (cp >= 0xE0020 && cp <= 0xE007F) ||
            (cp >= 0xE0100 && cp <= 0xE01EF))
        {
            return true;
        }

        UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.OtherSymbol or UnicodeCategory.Control or UnicodeCategory.Format;
    }

    internal static string DeriveDirectTitle(string url)
    {
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? uri))
        {
            string rawName = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(rawName))
            {
                return Uri.UnescapeDataString(rawName);
            }

            if (!string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }
        }

        return "Online Video";
    }

    internal static OnlineVideoResolution? ParseYtDlpJson(
        string? json,
        string fallbackTitle,
        int maxHeight = 1080,
        HardwareVideoCapabilities? caps = null,
        bool forceAudioOnly = false)
    {
        ParsedVideoPackage? package = ParseYtDlpPackage(
            json,
            fallbackTitle,
            caps ?? HardwareVideoCapabilities.GetEffectiveCurrent(),
            forceAudioOnly);
        return package?.ToResolution(BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight));
    }

    private sealed record ParsedVideoPackage(
        string Title,
        string? ThumbnailUrl,
        string? Duration,
        string? Channel,
        bool IsLive,
        string? AudioStreamUrl,
        IReadOnlyDictionary<string, string>? AudioHttpHeaders,
        string? AudioFileExtension,
        string? SplitAudioMeta,
        string? SplitAudioCodec,
        double SplitAudioBitrateKbps,
        long? SplitAudioFileSizeBytes,
        IReadOnlyList<ResolvedVideoQuality> Qualities,
        bool IsAudioOnly = false,
        bool IsPreview = false)
    {
        public OnlineVideoResolution ToResolution(int normalizedMaxHeight)
        {
            if (IsAudioOnly)
            {
                return new OnlineVideoResolution(
                    AudioStreamUrl ?? string.Empty,
                    Title,
                    IsDirect: false,
                    StreamMeta: SplitAudioMeta,
                    ThumbnailUrl,
                    Duration,
                    Channel,
                    IsLive: false,
                    AudioStreamUrl: null,
                    Qualities: [],
                    HttpHeaders: AudioHttpHeaders,
                    FileExtension: AudioFileExtension,
                    AudioHttpHeaders: null,
                    AudioFileExtension: null,
                    AudioMeta: SplitAudioMeta,
                    VideoSummary: null,
                    RequiresLiveSegmentProxy: false,
                    AudioCodec: SplitAudioCodec,
                    AudioBitrateKbps: SplitAudioBitrateKbps,
                    AudioFileSizeBytes: SplitAudioFileSizeBytes,
                    IsAudioOnly: true,
                    IsPreview: IsPreview);
            }

            ResolvedVideoQuality selected = Qualities[^1];
            foreach (ResolvedVideoQuality q in Qualities)
            {
                if (q.Height <= normalizedMaxHeight)
                {
                    selected = q;
                    break;
                }
            }

            string? audioMeta = selected.UsesSplitAudio
                ? SplitAudioMeta
                : FormatMuxedAudioMeta(selected.StreamMeta);

            return new OnlineVideoResolution(
                selected.StreamUrl,
                Title,
                IsDirect: false,
                selected.StreamMeta,
                ThumbnailUrl,
                Duration,
                Channel,
                IsLive,
                selected.UsesSplitAudio ? AudioStreamUrl : null,
                Qualities,
                selected.HttpHeaders,
                selected.FileExtension,
                selected.UsesSplitAudio ? AudioHttpHeaders : null,
                selected.UsesSplitAudio ? AudioFileExtension : null,
                audioMeta,
                selected.VideoSummary,
                selected.RequiresLiveSegmentProxy,
                selected.UsesSplitAudio ? SplitAudioCodec : selected.MuxedAudioCodec,
                selected.UsesSplitAudio ? SplitAudioBitrateKbps : 0,
                selected.UsesSplitAudio ? SplitAudioFileSizeBytes : null);
        }
    }

    private readonly record struct VideoCandidate(
        string Url,
        string? Vcodec,
        string? Acodec,
        int Width,
        int Height,
        double Fps,
        string Protocol,
        string Ext,
        double Bitrate,
        bool IsHdr,
        string? DynamicRange,
        long? FileSizeBytes,
        bool IsVideoOnly,
        bool IsHls,
        bool IsMp4OrM3u8,
        IReadOnlyDictionary<string, string>? HttpHeaders)
    {
        public bool IsMuxed => !IsVideoOnly;
    }

    private static ParsedVideoPackage? ParseYtDlpPackage(
        string? json,
        string fallbackTitle,
        HardwareVideoCapabilities caps,
        bool forceAudioOnly = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int unwrapDepth = 0;
            while (unwrapDepth++ < 4 &&
                   string.Equals(GetJsonString(root, "_type"), "playlist", StringComparison.OrdinalIgnoreCase) &&
                   root.TryGetProperty("entries", out JsonElement entries) &&
                   entries.ValueKind == JsonValueKind.Array &&
                   entries.GetArrayLength() > 0 &&
                   entries[0].ValueKind == JsonValueKind.Object)
            {
                root = entries[0];
            }

            string rawTitle = GetJsonString(root, "title", normalizeNaNone: true)
                ?? (string.IsNullOrWhiteSpace(fallbackTitle) ? "Online Video" : fallbackTitle);
            string title = SanitizeTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = string.IsNullOrWhiteSpace(fallbackTitle) ? "Online Video" : fallbackTitle;
            }
            string? thumbnailUrl = GetJsonString(root, "thumbnail", normalizeNaNone: true);
            double durationSeconds = GetJsonDouble(root, "duration");
            string? duration = GetJsonString(root, "duration_string", normalizeNaNone: true) ?? FormatDuration(durationSeconds);
            string? channel = SanitizeTextOrNull(
                (forceAudioOnly ? GetJsonString(root, "artist", normalizeNaNone: true) : null) ??
                GetJsonString(root, "channel", normalizeNaNone: true) ??
                GetJsonString(root, "uploader", normalizeNaNone: true));
            bool isLive = GetJsonBool(root, "is_live");
            string? extractor = GetJsonString(root, "extractor", normalizeNaNone: true);
            string? webpageUrl = GetJsonString(root, "webpage_url", normalizeNaNone: true);
            bool isSoundCloud = IsSoundCloudSource(extractor, webpageUrl);

            IReadOnlyDictionary<string, string>? rootHeaders = ReadSanitizedHeaders(root, baseHeaders: null);

            var videoCandidates = new List<VideoCandidate>();
            string? bestAudioUrl = null;
            string? bestAudioExt = null;
            string? bestAudioCodec = null;
            IReadOnlyDictionary<string, string>? bestAudioHeaders = null;
            int bestAudioRank = -1;
            double bestAudioBitrate = -1;
            long? bestAudioFileSizeBytes = null;
            bool bestAudioIsPreview = false;

            bool hasFormats = root.TryGetProperty("formats", out JsonElement formatsProp) &&
                              formatsProp.ValueKind == JsonValueKind.Array &&
                              formatsProp.GetArrayLength() > 0;

            if (hasFormats)
            {
                foreach (JsonElement el in formatsProp.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object)
                    {
                        CollectFormat(
                            el,
                            topLevelFallback: false,
                            rootHeaders,
                            caps,
                            videoCandidates,
                            ref bestAudioUrl,
                            ref bestAudioExt,
                            ref bestAudioCodec,
                            ref bestAudioHeaders,
                            ref bestAudioRank,
                            ref bestAudioBitrate,
                            ref bestAudioFileSizeBytes,
                            ref bestAudioIsPreview);
                    }
                }
            }
            else
            {
                CollectFormat(
                    root,
                    topLevelFallback: true,
                    rootHeaders,
                    caps,
                    videoCandidates,
                    ref bestAudioUrl,
                    ref bestAudioExt,
                    ref bestAudioCodec,
                    ref bestAudioHeaders,
                    ref bestAudioRank,
                    ref bestAudioBitrate,
                    ref bestAudioFileSizeBytes,
                    ref bestAudioIsPreview);
            }

            if (forceAudioOnly || videoCandidates.Count == 0)
            {
                if (bestAudioUrl is null)
                {
                    return null;
                }

                string? audioMeta = FormatSplitAudioMeta(bestAudioExt, bestAudioCodec, bestAudioBitrate);
                bool isPreview = bestAudioIsPreview || (isSoundCloud && durationSeconds is > 0 and <= 30.5);
                return new ParsedVideoPackage(
                    title,
                    thumbnailUrl,
                    duration,
                    channel,
                    IsLive: false,
                    bestAudioUrl,
                    bestAudioHeaders,
                    bestAudioExt,
                    audioMeta,
                    bestAudioCodec,
                    bestAudioBitrate > 0 ? bestAudioBitrate : 0,
                    bestAudioFileSizeBytes,
                    Qualities: [],
                    IsAudioOnly: true,
                    IsPreview: isPreview);
            }

            if (HasAnySdr(videoCandidates))
            {
                videoCandidates.RemoveAll(static c => c.IsHdr);
            }

            bool usesSplitAudio = false;
            string? effectiveAudioUrl = null;
            string? effectiveAudioExt = null;
            IReadOnlyDictionary<string, string>? effectiveAudioHeaders = null;

            if (isLive)
            {
                if (Exists(videoCandidates, static c => c.IsMuxed && c.IsHls))
                {
                    int maxMuxedHlsHeight = MaxCandidateHeight(videoCandidates, static c => c.IsMuxed && c.IsHls);
                    videoCandidates.RemoveAll(c =>
                        !(c.IsMuxed && c.IsHls) &&
                        !(c.Height > maxMuxedHlsHeight && IsLiveAdaptiveWebmCandidate(c)));
                }
                else if (Exists(videoCandidates, static c => c.IsMuxed))
                {
                    videoCandidates.RemoveAll(static c => !c.IsMuxed);
                }

                if (bestAudioUrl is not null && Exists(videoCandidates, static c => IsLiveAdaptiveWebmCandidate(c)))
                {
                    effectiveAudioUrl = bestAudioUrl;
                    effectiveAudioExt = bestAudioExt;
                    effectiveAudioHeaders = bestAudioHeaders;
                }
            }
            else
            {
                if (bestAudioUrl is not null && Exists(videoCandidates, static c => c.IsVideoOnly))
                {
                    videoCandidates.RemoveAll(static c => !c.IsVideoOnly);
                    usesSplitAudio = true;
                    effectiveAudioUrl = bestAudioUrl;
                    effectiveAudioExt = bestAudioExt;
                    effectiveAudioHeaders = bestAudioHeaders;
                }
                else if (Exists(videoCandidates, static c => c.IsMuxed))
                {
                    videoCandidates.RemoveAll(static c => !c.IsMuxed);
                }
            }

            List<VideoCandidate> selectedTiers = SelectHeightTiers(videoCandidates);
            if (selectedTiers.Count == 0)
            {
                return null;
            }

            var qualities = new List<ResolvedVideoQuality>(selectedTiers.Count);
            foreach (VideoCandidate c in selectedTiers)
            {
                int tierHeight = ResolveTierHeight(c);
                string label = BackdropCatalog.FormatOnlineVideoQualityLabel(tierHeight);
                string codecShort = FormatCodecShort(c.Vcodec);
                bool requiresLiveProxy = isLive && IsLiveAdaptiveWebmCandidate(c);
                bool tierUsesSplitAudio = requiresLiveProxy
                    ? effectiveAudioUrl is not null
                    : usesSplitAudio;
                qualities.Add(new ResolvedVideoQuality(
                    tierHeight,
                    label,
                    c.Url,
                    tierUsesSplitAudio,
                    FormatStreamMeta(c, isLive),
                    c.HttpHeaders,
                    string.IsNullOrEmpty(c.Ext) ? null : c.Ext,
                    codecShort,
                    FormatVideoSummary(c, codecShort, requiresLiveProxy),
                    requiresLiveProxy,
                    c.Fps,
                    c.Bitrate,
                    c.DynamicRange,
                    c.FileSizeBytes,
                    tierUsesSplitAudio ? null : c.Acodec));
            }

            string? splitAudioMeta = effectiveAudioUrl is not null
                ? FormatSplitAudioMeta(effectiveAudioExt, bestAudioCodec, bestAudioBitrate)
                : null;

            return new ParsedVideoPackage(
                title,
                thumbnailUrl,
                duration,
                channel,
                isLive,
                effectiveAudioUrl,
                effectiveAudioHeaders,
                effectiveAudioExt,
                splitAudioMeta,
                effectiveAudioUrl is not null ? bestAudioCodec : null,
                effectiveAudioUrl is not null && bestAudioBitrate > 0 ? bestAudioBitrate : 0,
                effectiveAudioUrl is not null ? bestAudioFileSizeBytes : null,
                qualities);
        }
    }

    private static void CollectFormat(
        JsonElement el,
        bool topLevelFallback,
        IReadOnlyDictionary<string, string>? rootHeaders,
        HardwareVideoCapabilities caps,
        List<VideoCandidate> videoCandidates,
        ref string? bestAudioUrl,
        ref string? bestAudioExt,
        ref string? bestAudioCodec,
        ref IReadOnlyDictionary<string, string>? bestAudioHeaders,
        ref int bestAudioRank,
        ref double bestAudioBitrate,
        ref long? bestAudioFileSizeBytes,
        ref bool bestAudioIsPreview)
    {
        if (!TryParseHttpUri(GetJsonString(el, "url"), out string validUrl, out Uri? formatUri))
        {
            return;
        }

        if (GetJsonBool(el, "has_drm"))
        {
            return;
        }

        string path = formatUri!.AbsolutePath;
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string ext = (GetJsonString(el, "ext") ?? string.Empty).ToLowerInvariant();
        if (NonMediaExtensions.Contains(ext))
        {
            return;
        }

        string protocol = GetJsonString(el, "protocol") ?? string.Empty;
        if (!IsSupportedProtocol(protocol))
        {
            return;
        }

        string? vcodec = GetJsonString(el, "vcodec");
        string? acodec = GetJsonString(el, "acodec");
        string? videoExt = GetJsonString(el, "video_ext");
        string? formatNote = GetJsonString(el, "format_note");

        if (topLevelFallback &&
            (!TopLevelMediaExtensions.Contains(ext) ||
             string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (acodec is not null && !string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase))
            {
                int audioRank = GetAudioRank(ext, protocol, acodec);
                if (audioRank < 0)
                {
                    return;
                }
                double abr = GetJsonDouble(el, "abr");
                double audioBitrate = abr > 0 ? abr : GetJsonDouble(el, "tbr");
                string? formatId = GetJsonString(el, "format_id");
                bool isPreviewFormat = (formatId is not null && formatId.Contains("_preview", StringComparison.OrdinalIgnoreCase)) ||
                                       validUrl.Contains("/preview/", StringComparison.OrdinalIgnoreCase);

                bool better = bestAudioUrl is null ||
                              (bestAudioIsPreview && !isPreviewFormat) ||
                              (bestAudioIsPreview == isPreviewFormat &&
                               (audioRank > bestAudioRank || (audioRank == bestAudioRank && audioBitrate > bestAudioBitrate)));
                if (better)
                {
                    bestAudioRank = audioRank;
                    bestAudioBitrate = audioBitrate;
                    bestAudioUrl = validUrl;
                    bestAudioExt = string.IsNullOrEmpty(ext) ? null : ext;
                    bestAudioCodec = acodec;
                    bestAudioHeaders = topLevelFallback ? rootHeaders : ReadSanitizedHeaders(el, rootHeaders);
                    bestAudioFileSizeBytes = ReadFileSizeBytes(el);
                    bestAudioIsPreview = isPreviewFormat;
                }
            }
            return;
        }

        bool isHls = protocol.StartsWith("m3u8", StringComparison.OrdinalIgnoreCase);
        int height = GetJsonInt(el, "height");
        bool allowMissingVcodec = topLevelFallback ||
                                  (height > 0 &&
                                   !string.Equals(videoExt, "none", StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(formatNote, "Timeline", StringComparison.OrdinalIgnoreCase) &&
                                   (isHls || string.Equals(videoExt, "mp4", StringComparison.OrdinalIgnoreCase) || string.Equals(videoExt, "webm", StringComparison.OrdinalIgnoreCase)));

        if ((vcodec is null && !allowMissingVcodec) ||
            string.Equals(vcodec, "images", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!IsPlayableVideoCodec(vcodec, ext, isHls, caps))
        {
            return;
        }

        string? dynamicRange = GetJsonString(el, "dynamic_range", normalizeNaNone: true);
        bool isHdr = (dynamicRange is not null && !string.Equals(dynamicRange, "SDR", StringComparison.OrdinalIgnoreCase)) ||
                     (vcodec is not null && (vcodec.StartsWith("vp09.02", StringComparison.OrdinalIgnoreCase) ||
                                             vcodec.StartsWith("vp9.2", StringComparison.OrdinalIgnoreCase)));

        int width = GetJsonInt(el, "width");
        double fps = GetJsonDouble(el, "fps");
        double tbr = GetJsonDouble(el, "tbr");
        double bitrate = tbr > 0 ? tbr : GetJsonDouble(el, "vbr");
        string resolvedRange = dynamicRange ?? (isHdr ? "HDR" : "SDR");
        long? fileSizeBytes = ReadFileSizeBytes(el);
        bool isVideoOnly = string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase);
        bool isMp4OrM3u8 = isHls || string.Equals(ext, "mp4", StringComparison.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string>? headers = topLevelFallback ? rootHeaders : ReadSanitizedHeaders(el, rootHeaders);

        videoCandidates.Add(new VideoCandidate(
            validUrl,
            vcodec,
            acodec,
            width,
            height,
            fps,
            protocol,
            ext,
            bitrate,
            isHdr,
            resolvedRange,
            fileSizeBytes,
            isVideoOnly,
            isHls,
            isMp4OrM3u8,
            headers));
    }

    private static IReadOnlyDictionary<string, string>? ReadSanitizedHeaders(
        JsonElement obj,
        IReadOnlyDictionary<string, string>? baseHeaders)
    {
        bool hasOwnHeaders = obj.TryGetProperty("http_headers", out JsonElement headersEl) &&
                             headersEl.ValueKind == JsonValueKind.Object;
        if (!hasOwnHeaders)
        {
            return baseHeaders;
        }

        var merged = baseHeaders is not null
            ? new Dictionary<string, string>(baseHeaders, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty prop in headersEl.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(prop.Name) ||
                StrippedHeaders.Contains(prop.Name) ||
                prop.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? val = prop.Value.GetString();
            if (!string.IsNullOrWhiteSpace(val))
            {
                merged[prop.Name] = val.Trim();
            }
        }

        return merged.Count > 0 ? merged.AsReadOnly() : null;
    }

    internal static bool IsSoundCloudSource(string? extractor, string? url) =>
        (extractor is not null && extractor.StartsWith("soundcloud", StringComparison.OrdinalIgnoreCase)) ||
        (url is not null && url.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase));

    internal static bool IsBandcampSource(string? extractor, string? url) =>
        (extractor is not null && extractor.StartsWith("bandcamp", StringComparison.OrdinalIgnoreCase)) ||
        (url is not null && url.Contains("bandcamp.com", StringComparison.OrdinalIgnoreCase));

    internal static bool IsYouTubeMusicSource(string? url) =>
        url is not null && url.Contains("music.youtube.com", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAudioOnlySource(string? extractor, string? url) =>
        IsSoundCloudSource(extractor, url) || IsBandcampSource(extractor, url) || IsYouTubeMusicSource(url);

    private static bool IsSupportedProtocol(string protocol) =>
        string.IsNullOrEmpty(protocol) ||
        string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase) ||
        protocol.StartsWith("m3u8", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlayableVideoCodec(string? vcodec, string ext, bool isHls, HardwareVideoCapabilities caps)
    {
        if (vcodec is not null)
        {
            if (!caps.CanHardwareDecodeAv1 && vcodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!caps.CanHardwareDecodeHevc &&
                (vcodec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) ||
                 vcodec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) ||
                 vcodec.StartsWith("hevc", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (vcodec.StartsWith("vp", StringComparison.OrdinalIgnoreCase))
            {
                // Media Foundation HLS cannot decode VP9 inside fMP4 m3u8 playlists (0xC00D36CB); allow VP9 only in non-HLS WebM.
                return caps.CanPlayWebmVp9 && !isHls && string.Equals(ext, "webm", StringComparison.OrdinalIgnoreCase);
            }
        }

        return caps.CanPlayWebmVp9 || !string.Equals(ext, "webm", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetAudioRank(string ext, string protocol, string acodec)
    {
        if (acodec.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase) ||
            acodec.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase) ||
            acodec.StartsWith("eac3", StringComparison.OrdinalIgnoreCase) ||
            acodec.StartsWith("dts", StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }
        if (protocol.StartsWith("m3u8", StringComparison.OrdinalIgnoreCase)) return 1;
        bool isAac = acodec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ||
                     acodec.StartsWith("aac", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(ext, "m4a", StringComparison.OrdinalIgnoreCase)) return isAac ? 4 : 3;
        if (isAac ||
            string.Equals(ext, "aac", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }
        return 0;
    }

    private static int ResolveTierHeight(VideoCandidate c) =>
        c.Width > 0 && c.Height > 0 ? Math.Min(c.Width, c.Height) : c.Height;

    private static List<VideoCandidate> SelectHeightTiers(List<VideoCandidate> candidates)
    {
        var bestByHeight = new Dictionary<int, VideoCandidate>();
        foreach (VideoCandidate c in candidates)
        {
            int tierHeight = ResolveTierHeight(c);
            if (tierHeight is < 720 or > 2160)
            {
                continue;
            }

            if (!bestByHeight.TryGetValue(tierHeight, out VideoCandidate current) || IsBetterCandidate(c, current))
            {
                bestByHeight[tierHeight] = c;
            }
        }

        if (bestByHeight.Count > 0)
        {
            var tiers = new List<VideoCandidate>(bestByHeight.Values);
            tiers.Sort(static (a, b) => ResolveTierHeight(b).CompareTo(ResolveTierHeight(a)));
            return tiers;
        }

        VideoCandidate? bestLow = null;
        foreach (VideoCandidate c in candidates)
        {
            int tierHeight = ResolveTierHeight(c);
            if (tierHeight is <= 0 or >= 720)
            {
                continue;
            }

            if (bestLow is null ||
                tierHeight > ResolveTierHeight(bestLow.Value) ||
                (tierHeight == ResolveTierHeight(bestLow.Value) && IsBetterCandidate(c, bestLow.Value)))
            {
                bestLow = c;
            }
        }

        if (bestLow is not null)
        {
            return [bestLow.Value];
        }

        VideoCandidate? bestAny = null;
        foreach (VideoCandidate c in candidates)
        {
            if (bestAny is null)
            {
                bestAny = c;
                continue;
            }

            if (c.Height > 0 && bestAny.Value.Height > 0 && c.Height != bestAny.Value.Height)
            {
                if (c.Height < bestAny.Value.Height)
                {
                    bestAny = c;
                }
            }
            else if (IsBetterCandidate(c, bestAny.Value))
            {
                bestAny = c;
            }
        }

        return bestAny is not null ? [bestAny.Value] : [];
    }

    private static bool IsBetterCandidate(in VideoCandidate a, in VideoCandidate b)
    {
        bool aCap60 = a.Fps <= 60.0;
        bool bCap60 = b.Fps <= 60.0;
        if (aCap60 != bCap60) return aCap60;

        int fpsCmp = a.Fps.CompareTo(b.Fps);
        if (fpsCmp != 0) return fpsCmp > 0;

        int codecCmp = GetCodecRank(a.Vcodec).CompareTo(GetCodecRank(b.Vcodec));
        if (codecCmp != 0) return codecCmp > 0;

        if (a.IsMp4OrM3u8 != b.IsMp4OrM3u8) return a.IsMp4OrM3u8;

        return a.Bitrate > b.Bitrate;
    }

    private static int GetCodecRank(string? vcodec)
    {
        if (string.IsNullOrEmpty(vcodec)) return 0;
        if (vcodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return 4;
        if (vcodec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("hevc", StringComparison.OrdinalIgnoreCase)) return 3;
        // Prefer H.264 MP4 over VP9 WebM at <=1080p for reliable Media Foundation seeking; 2K/4K still picks VP9 WebM when H.264 is absent.
        if (vcodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("h264", StringComparison.OrdinalIgnoreCase)) return 2;
        if (vcodec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private static bool HasAnySdr(List<VideoCandidate> candidates)
    {
        foreach (VideoCandidate c in candidates)
        {
            if (!c.IsHdr) return true;
        }
        return false;
    }

    private static bool IsLiveAdaptiveWebmCandidate(in VideoCandidate c) =>
        !c.IsHls &&
        c.IsVideoOnly &&
        string.Equals(c.Ext, "webm", StringComparison.OrdinalIgnoreCase);

    private static int MaxCandidateHeight(List<VideoCandidate> candidates, Predicate<VideoCandidate> predicate)
    {
        int max = 0;
        foreach (VideoCandidate c in candidates)
        {
            if (predicate(c) && c.Height > max)
            {
                max = c.Height;
            }
        }
        return max;
    }

    private static bool Exists(List<VideoCandidate> candidates, Predicate<VideoCandidate> predicate)
    {
        foreach (VideoCandidate c in candidates)
        {
            if (predicate(c)) return true;
        }
        return false;
    }

    private static string FormatStreamMeta(in VideoCandidate c, bool isLive)
    {
        string vcodec = c.Vcodec ?? "none";
        string acodec = c.Acodec ?? "none";
        string proto = string.IsNullOrEmpty(c.Protocol) ? "none" : c.Protocol;
        string ext = string.IsNullOrEmpty(c.Ext) ? "none" : c.Ext;

        if (c.Height > 0)
        {
            int width = c.Width > 0 ? c.Width : (int)Math.Round(c.Height * 16.0 / 9.0);
            int fps = c.Fps > 0 ? (int)Math.Round(c.Fps) : 0;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"vcodec={vcodec} acodec={acodec} {width}x{c.Height}@{fps} proto={proto} ext={ext} live={isLive}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"vcodec={vcodec} acodec={acodec} proto={proto} ext={ext} live={isLive}");
    }

    private static long? ReadFileSizeBytes(JsonElement el)
    {
        double exact = GetJsonDouble(el, "filesize");
        if (exact > 0) return (long)Math.Round(exact);

        double approx = GetJsonDouble(el, "filesize_approx");
        return approx > 0 ? (long)Math.Round(approx) : null;
    }

    internal static OnlineVideoInfo FormatOnlineVideoInfo(
        OnlineVideoResolution? resolution,
        int activeHeight,
        uint naturalWidth,
        uint naturalHeight,
        bool isActive,
        bool isPaused,
        bool isBuffering,
        double bufferingProgress,
        bool isLive)
    {
        if (resolution?.IsAudioOnly == true)
        {
            string audioOnlyCodec = FormatFriendlyCodec(
                resolution.AudioCodec ?? ExtractStreamMetaToken(resolution.StreamMeta, "acodec"));
            string audioOnlyRate = resolution.AudioBitrateKbps > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(resolution.AudioBitrateKbps):N0} kbps")
                : "—";
            int audioPct = (int)Math.Clamp(Math.Round(bufferingProgress * 100.0), 0.0, 100.0);
            string audioBuffer = isBuffering
                ? string.Create(CultureInfo.InvariantCulture, $"Buffering · {audioPct}%")
                : (isPaused
                    ? string.Create(CultureInfo.InvariantCulture, $"Paused · {audioPct}%")
                    : (isActive ? string.Create(CultureInfo.InvariantCulture, $"Playing · {audioPct}%") : "Idle"));
            string audioSize = resolution.AudioFileSizeBytes is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{resolution.AudioFileSizeBytes.Value / (1024.0 * 1024.0):0.0} MB")
                : "—";
            return new OnlineVideoInfo("—", audioOnlyCodec, audioOnlyRate, audioBuffer, "—", audioSize);
        }

        ResolvedVideoQuality? activeQuality = null;
        if (resolution?.Qualities is { Count: > 0 } qualities)
        {
            foreach (ResolvedVideoQuality q in qualities)
            {
                if (q.Height == activeHeight)
                {
                    activeQuality = q;
                    break;
                }
            }
            activeQuality ??= qualities[0];
        }

        uint w = naturalWidth;
        uint h = naturalHeight;
        if ((w == 0 || h == 0) && activeHeight > 0)
        {
            h = (uint)activeHeight;
            w = (uint)Math.Round(activeHeight * 16.0 / 9.0);
        }

        double fps = activeQuality?.Fps ?? 0;
        string resText = w > 0 && h > 0
            ? (fps > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{w} × {h} @ {Math.Round(fps)} fps")
                : string.Create(CultureInfo.InvariantCulture, $"{w} × {h}"))
            : "—";

        string? streamMeta = activeQuality?.StreamMeta ?? resolution?.StreamMeta;
        string videoCodec = FormatFriendlyCodec(
            activeQuality?.CodecShort ?? ExtractStreamMetaToken(streamMeta, "vcodec"));
        bool usesSplitAudio = activeQuality?.UsesSplitAudio ?? !string.IsNullOrEmpty(resolution?.AudioStreamUrl);
        string? rawAudioCodec = usesSplitAudio
            ? resolution?.AudioCodec
            : (activeQuality?.MuxedAudioCodec ?? resolution?.AudioCodec ?? ExtractStreamMetaToken(streamMeta, "acodec"));
        string audioCodec = FormatFriendlyCodec(rawAudioCodec);
        string codecsText = $"Video: {videoCodec} / Audio: {audioCodec}";

        double vKbps = activeQuality?.VideoBitrateKbps ?? 0;
        double aKbps = usesSplitAudio ? (resolution?.AudioBitrateKbps ?? 0) : 0;
        string vRate = vKbps > 0 ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(vKbps):N0} kbps") : "—";
        string aRate = aKbps > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(aKbps):N0} kbps")
            : (!usesSplitAudio && audioCodec is not "None" and not "Unknown" ? "Muxed" : "—");
        string bitrateText = $"Video: {vRate} / Audio: {aRate}";

        int pct = (int)Math.Clamp(Math.Round(bufferingProgress * 100.0), 0.0, 100.0);
        string bufferText = isBuffering
            ? string.Create(CultureInfo.InvariantCulture, $"Buffering · {pct}%")
            : (isPaused
                ? string.Create(CultureInfo.InvariantCulture, $"Paused · {pct}%")
                : (isActive ? string.Create(CultureInfo.InvariantCulture, $"Playing · {pct}%") : "Idle"));

        string rangeText = !string.IsNullOrWhiteSpace(activeQuality?.DynamicRange)
            ? activeQuality.DynamicRange
            : (resolution != null || isActive ? "SDR" : "—");

        string sizeText;
        if (isLive)
        {
            sizeText = "Live";
        }
        else if (activeQuality?.FileSizeBytes is > 0)
        {
            long totalBytes = activeQuality.FileSizeBytes.Value + (usesSplitAudio ? (resolution?.AudioFileSizeBytes ?? 0) : 0);
            double mb = totalBytes / (1024.0 * 1024.0);
            sizeText = mb >= 1024.0
                ? string.Create(CultureInfo.InvariantCulture, $"{mb / 1024.0:0.00} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        }
        else
        {
            sizeText = "—";
        }

        return new OnlineVideoInfo(resText, codecsText, bitrateText, bufferText, rangeText, sizeText);
    }

    private static string? ExtractStreamMetaToken(string? streamMeta, string key)
    {
        if (string.IsNullOrWhiteSpace(streamMeta)) return null;

        string prefix = $"{key}=";
        foreach (string token in streamMeta.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return token[prefix.Length..];
            }
        }
        return null;
    }

    internal static string FormatFriendlyCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return "Unknown";

        string c = codec.Trim();
        if (string.Equals(c, "none", StringComparison.OrdinalIgnoreCase)) return "None";
        if (c.StartsWith("av01", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("av1", StringComparison.OrdinalIgnoreCase)) return "AV1";
        if (c.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("hevc", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("h265", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("h.265", StringComparison.OrdinalIgnoreCase)) return "HEVC (H.265)";
        if (c.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("h264", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("h.264", StringComparison.OrdinalIgnoreCase)) return "AVC (H.264)";
        if (c.StartsWith("vp09", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("vp9", StringComparison.OrdinalIgnoreCase)) return "VP9";
        if (c.StartsWith("vp8", StringComparison.OrdinalIgnoreCase)) return "VP8";
        if (c.StartsWith("opus", StringComparison.OrdinalIgnoreCase)) return "Opus";
        if (c.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("aac", StringComparison.OrdinalIgnoreCase)) return "AAC";
        if (c.StartsWith("vorbis", StringComparison.OrdinalIgnoreCase)) return "Vorbis";
        if (c.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("ec3", StringComparison.OrdinalIgnoreCase)) return "E-AC-3";
        if (c.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("ac3", StringComparison.OrdinalIgnoreCase)) return "AC-3";
        if (c.StartsWith("flac", StringComparison.OrdinalIgnoreCase)) return "FLAC";
        if (c.StartsWith("mp3", StringComparison.OrdinalIgnoreCase)) return "MP3";
        return c.ToUpperInvariant();
    }

    private static string FormatCodecShort(string? vcodec)
    {
        if (string.IsNullOrWhiteSpace(vcodec)) return string.Empty;
        if (vcodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return "av1";
        if (vcodec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("hevc", StringComparison.OrdinalIgnoreCase)) return "hevc";
        if (vcodec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase)) return "vp9";
        if (vcodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ||
            vcodec.StartsWith("h264", StringComparison.OrdinalIgnoreCase)) return "h264";
        return vcodec;
    }

    private static string FormatVideoSummary(in VideoCandidate c, string codecShort, bool isLiveAdaptiveProxy = false)
    {
        int w = c.Width > 0 ? c.Width : (c.Height > 0 ? (int)Math.Round(c.Height * 16.0 / 9.0) : 0);
        string res = c.Height > 0 ? (c.Fps > 0 ? $"{w}x{c.Height} @ {Math.Round(c.Fps)}fps" : $"{w}x{c.Height}") : "Unknown";
        string codecName = codecShort switch { "av1" => "AV1", "hevc" => "HEVC", "vp9" => "VP9", "h264" => "H.264", _ => c.Vcodec ?? "Unknown" };
        string codec = !string.IsNullOrEmpty(c.Vcodec) && !string.Equals(codecName, c.Vcodec, StringComparison.OrdinalIgnoreCase) ? $"{codecName} ({c.Vcodec})" : codecName;
        string proto = isLiveAdaptiveProxy ? "Live DASH" : (c.IsHls ? "HLS (m3u8)" : (string.IsNullOrEmpty(c.Protocol) ? "https" : c.Protocol));
        return string.IsNullOrEmpty(c.Ext) ? $"{res}, {codec}, {proto}" : $"{res}, {codec}, {c.Ext}, {proto}";
    }

    private static string FormatSplitAudioMeta(string? ext, string? acodec, double bitrateKbps)
    {
        string container = string.IsNullOrWhiteSpace(ext) ? "Audio" : ext.Trim().ToUpperInvariant();
        string codecPart = string.IsNullOrWhiteSpace(acodec) ? string.Empty : $" ({acodec})";
        return bitrateKbps > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Split {container}{codecPart}, {Math.Round(bitrateKbps)} kbps")
            : $"Split {container}{codecPart}";
    }

    private static string? FormatMuxedAudioMeta(string? streamMeta)
    {
        if (string.IsNullOrWhiteSpace(streamMeta)) return null;
        foreach (string token in streamMeta.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!token.StartsWith("acodec=", StringComparison.OrdinalIgnoreCase)) continue;
            string acodec = token[7..];
            return string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase)
                ? "None"
                : $"Muxed ({acodec})";
        }
        return null;
    }

    private static string? FormatDuration(double seconds)
    {
        if (seconds <= 0 || !double.IsFinite(seconds))
        {
            return null;
        }

        TimeSpan ts = TimeSpan.FromSeconds(Math.Round(seconds));
        return ts.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes}:{ts.Seconds:D2}");
    }

    internal static string? GetJsonString(JsonElement obj, string propertyName, bool normalizeNaNone = false)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = prop.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (normalizeNaNone &&
            (string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return trimmed;
    }

    private static bool GetJsonBool(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;

    private static int GetJsonInt(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (prop.TryGetInt32(out int intVal))
        {
            return intVal;
        }

        return prop.TryGetDouble(out double dblVal) && double.IsFinite(dblVal)
            ? (int)Math.Round(dblVal)
            : 0;
    }

    internal static string? FormatViewCount(long count)
    {
        if (count <= 0) return null;
        if (count >= 1_000_000_000L) return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000_000_000.0:0.#}B views");
        if (count >= 1_000_000L) return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000_000.0:0.#}M views");
        if (count >= 1_000L) return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000.0:0.#}K views");
        return count == 1 ? "1 view" : string.Create(CultureInfo.InvariantCulture, $"{count} views");
    }

    internal static string? FormatRelativeAge(double unixSeconds, DateTime? utcNow = null)
    {
        if (unixSeconds <= 0 || !double.IsFinite(unixSeconds) || unixSeconds > 4102444800.0)
        {
            return null;
        }

        TimeSpan age = (utcNow ?? DateTime.UtcNow) - DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds).UtcDateTime;
        if (age.TotalSeconds < 0) return null;
        if (age.TotalMinutes < 1) return "Just now";
        if (age.TotalHours < 1) return FormatUnit((int)age.TotalMinutes, "minute");
        if (age.TotalDays < 1) return FormatUnit((int)age.TotalHours, "hour");
        if (age.TotalDays < 30) return FormatUnit((int)age.TotalDays, "day");
        if (age.TotalDays < 365) return FormatUnit((int)(age.TotalDays / 30), "month");
        return FormatUnit((int)(age.TotalDays / 365), "year");

        static string FormatUnit(int value, string unit) =>
            value == 1
                ? $"1 {unit} ago"
                : string.Create(CultureInfo.InvariantCulture, $"{value} {unit}s ago");
    }

    internal static long GetJsonLong(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (prop.TryGetInt64(out long longVal))
        {
            return longVal;
        }

        return prop.TryGetDouble(out double dblVal) && double.IsFinite(dblVal)
            ? (long)Math.Round(dblVal)
            : 0;
    }

    internal static double GetJsonDouble(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return prop.TryGetDouble(out double val) && double.IsFinite(val) ? val : 0;
    }

    internal static bool VerifySha256Sums(string? sumsContent, string filePath, string expectedFileName = "yt-dlp.exe")
    {
        if (string.IsNullOrWhiteSpace(sumsContent) || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        string? expectedHash = null;
        foreach (string rawLine in sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            string fileName = Path.GetFileName(parts[1].TrimStart('*'));
            if (string.Equals(fileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                expectedHash = parts[0].Trim();
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedHash) || expectedHash.Length != 64)
        {
            return false;
        }

        return VerifyFileSha256(filePath, expectedHash);
    }

    private static bool VerifyFileSha256(string filePath, string expectedHash)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actualHash = Convert.ToHexString(hash);
        return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    internal static int? TryParseResolvedHeight(string? streamMeta)
    {
        if (string.IsNullOrWhiteSpace(streamMeta))
        {
            return null;
        }

        foreach (string token in streamMeta.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int xIndex = token.IndexOf('x', StringComparison.OrdinalIgnoreCase);
            if (xIndex <= 0)
            {
                continue;
            }

            if (!int.TryParse(token.AsSpan(0, xIndex), NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) || width <= 0)
            {
                continue;
            }

            int atIndex = token.IndexOf('@', xIndex + 1);
            ReadOnlySpan<char> heightSpan = atIndex > xIndex
                ? token.AsSpan(xIndex + 1, atIndex - xIndex - 1)
                : token.AsSpan(xIndex + 1);

            if (int.TryParse(heightSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) && height > 0)
            {
                return Math.Min(width, height);
            }
        }

        return null;
    }

    internal static string FormatResolutionNotice(int requestedMaxHeight, OnlineVideoResolution resolved, HardwareVideoCapabilities caps)
    {
        int normalizedMax = BackdropCatalog.NormalizeOnlineVideoHeight(requestedMaxHeight);
        if (TryParseResolvedHeight(resolved.StreamMeta) is not int actualHeight || actualHeight >= normalizedMax)
        {
            return string.Empty;
        }

        string actualLabel = BackdropCatalog.FormatOnlineVideoQualityLabel(actualHeight);
        return !caps.CanHardwareDecodeAv1 && actualHeight >= 1080
            ? $"Playing {actualLabel} (highest GPU-supported stream)"
            : $"Playing {actualLabel} (highest available)";
    }

    private static bool HasHelperBinary()
    {
        string path = AppPaths.YtDlpExePath;
        return File.Exists(path) &&
               new FileInfo(path).Length > 0 &&
               Directory.Exists(Path.Combine(AppPaths.YtDlpDir, "_internal"));
    }

    private static bool HasQuickJsBinary()
    {
        string path = AppPaths.QuickJsExePath;
        return File.Exists(path) && new FileInfo(path).Length > 0;
    }

    private static bool TryParseHttpUri(string? url, out string trimmedUrl, out Uri? uri)
    {
        trimmedUrl = url?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedUrl) || !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out uri))
        {
            uri = null;
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                return line;
            }
        }

        return string.Empty;
    }
}
