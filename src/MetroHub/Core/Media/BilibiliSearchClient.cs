using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

/// <summary>
/// Unauthenticated Bilibili video search and autocomplete client using anonymous
/// <c>buvid3</c>/<c>buvid4</c> guest cookies and WBI (<c>wts</c> + <c>w_rid</c>) signing.
/// </summary>
internal static partial class BilibiliSearchClient
{
    private const string RefererUrl = "https://www.bilibili.com/";
    private const string SearchErrorMessage = "Couldn't search Bilibili right now. Try again.";
    private const string RateLimitMessage = "Bilibili is temporarily limiting searches. Try again in a moment.";
    private const int PageSize = 40;
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CookieTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan WbiKeyTtl = TimeSpan.FromHours(6);
    private static readonly SemaphoreSlim SessionGate = new(1, 1);
    private static readonly SocketsHttpHandler Handler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = DecompressionMethods.All
    };
    private static readonly HttpClient Client = new(Handler)
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        Timeout = ApiTimeout
    };

    private static ReadOnlySpan<byte> MixinKeyEncTab =>
    [
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    ];

    private sealed record Session(string Cookie, string MixinKey, DateTime CookieExpiresUtc, DateTime KeyExpiresUtc);
    private static Session? _session;

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    internal static async IAsyncEnumerable<OnlineVideoSearchResult> SearchStreamAsync(
        string query,
        int maxResults,
        bool liveOnly = false,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        int yielded = 0;

        for (int page = 1; yielded < maxResults; page++)
        {
            List<OnlineVideoSearchResult>? items = await FetchSearchPageAsync(query, page, seenIds, liveOnly, throwOnFailure: yielded == 0, ct).ConfigureAwait(false);
            if (items is not { Count: > 0 }) yield break;

            foreach (OnlineVideoSearchResult item in items)
            {
                yield return item;
                if (++yielded >= maxResults || liveOnly) yield break;
            }
        }
    }

    internal static async Task<IReadOnlyList<string>> GetSuggestionsAsync(string query, int maxResults, CancellationToken ct)
    {
        using var request = CreateRequest($"https://s.search.bilibili.com/main/suggest?term={Uri.EscapeDataString(query)}&main_ver=v1", cookie: null);
        return ParseSuggestionsJson(await OnlineVideoResolver.SendSuggestRequestAsync(request, ct).ConfigureAwait(false), maxResults);
    }

    internal static string BuildWbiMixinKey(string imgKey, string subKey)
    {
        string raw = imgKey + subKey;
        if (raw.Length < 64) return string.Empty;
        Span<char> chars = stackalloc char[32];
        ReadOnlySpan<byte> tab = MixinKeyEncTab;
        for (int i = 0; i < 32; i++) chars[i] = raw[tab[i]];
        return new string(chars);
    }

    // Keys are fixed in ASCII order: keyword, order, page, page_size, search_type, wts.
    internal static string BuildWbiSignedQuery(string keyword, int page, int pageSize, string mixinKey, long unixSeconds, string searchType = "video")
    {
        string cleanKeyword = StripWbiChars(keyword);
        string orderPart = string.Equals(searchType, "video", StringComparison.Ordinal) ? "order=click&" : string.Empty;
        string sizePart = pageSize > 0 ? $"page_size={pageSize}&" : string.Empty;
        string query = $"keyword={Uri.EscapeDataString(cleanKeyword)}&{orderPart}page={page}&{sizePart}search_type={searchType}&wts={unixSeconds}";
#pragma warning disable CA5351 // Bilibili's WBI request-signing protocol mandates MD5 (not used for security).
        string wRid = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(query + mixinKey)));
#pragma warning restore CA5351
        return $"{query}&w_rid={wRid}";
    }

    internal static List<OnlineVideoSearchResult> ParseVideoSearchJson(string? json, out int apiCode, HashSet<string>? seenIds = null)
    {
        apiCode = 0;
        if (string.IsNullOrWhiteSpace(json)) return [];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return []; }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];
            if (root.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.Number)
            {
                apiCode = code.GetInt32();
                if (apiCode != 0) return [];
            }
            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            {
                return [];
            }
            if (HasRiskVoucher(data))
            {
                apiCode = -352;
                return [];
            }
            if (!data.TryGetProperty("result", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            seenIds ??= new HashSet<string>(StringComparer.Ordinal);
            var results = new List<OnlineVideoSearchResult>(arr.GetArrayLength());
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? bvid = OnlineVideoResolver.GetJsonString(item, "bvid");
                if (!OnlineVideoResolver.IsSafeVideoId(bvid) || !seenIds.Add(bvid!)) continue;

                string? rawTitle = OnlineVideoResolver.GetJsonString(item, "title");
                string title = OnlineVideoResolver.SanitizeTitle(rawTitle is null ? null : StripHtmlTags(rawTitle));
                if (string.IsNullOrWhiteSpace(title)) continue;

                results.Add(new OnlineVideoSearchResult(
                    $"https://www.bilibili.com/video/{bvid}",
                    title,
                    OnlineVideoResolver.NormalizeThumbnailUrl(OnlineVideoResolver.GetJsonString(item, "pic")),
                    FormatDuration(OnlineVideoResolver.GetJsonString(item, "duration")),
                    OnlineVideoResolver.SanitizeTextOrNull(OnlineVideoResolver.GetJsonString(item, "author")),
                    IsLive: false,
                    OnlineVideoResolver.FormatViewCount(OnlineVideoResolver.GetJsonLong(item, "play")),
                    OnlineVideoResolver.FormatRelativeAge(OnlineVideoResolver.GetJsonDouble(item, "pubdate")),
                    IsAudioOnly: false));
            }
            return results;
        }
    }

    internal static List<OnlineVideoSearchResult> ParseLiveSearchJson(string? json, out int apiCode, HashSet<string>? seenIds = null)
    {
        apiCode = 0;
        if (string.IsNullOrWhiteSpace(json)) return [];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return []; }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];
            if (root.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.Number)
            {
                apiCode = code.GetInt32();
                if (apiCode != 0) return [];
            }
            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            {
                return [];
            }
            if (HasRiskVoucher(data))
            {
                apiCode = -352;
                return [];
            }
            if (!data.TryGetProperty("result", out JsonElement resultObj) || resultObj.ValueKind != JsonValueKind.Object ||
                !resultObj.TryGetProperty("live_room", out JsonElement rooms) || rooms.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            seenIds ??= new HashSet<string>(StringComparer.Ordinal);
            var results = new List<OnlineVideoSearchResult>(rooms.GetArrayLength());
            foreach (JsonElement room in rooms.EnumerateArray())
            {
                if (room.ValueKind != JsonValueKind.Object) continue;
                long roomId = OnlineVideoResolver.GetJsonLong(room, "roomid");
                if (roomId <= 0) continue;
                string roomKey = roomId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!seenIds.Add(roomKey)) continue;

                string? rawTitle = OnlineVideoResolver.GetJsonString(room, "title");
                string title = OnlineVideoResolver.SanitizeTitle(rawTitle is null ? null : StripHtmlTags(rawTitle));
                if (string.IsNullOrWhiteSpace(title)) continue;

                string? cover = OnlineVideoResolver.NormalizeThumbnailUrl(
                    OnlineVideoResolver.GetJsonString(room, "cover") ?? OnlineVideoResolver.GetJsonString(room, "user_cover"));
                results.Add(new OnlineVideoSearchResult(
                    $"https://live.bilibili.com/{roomKey}",
                    title,
                    cover,
                    Duration: null,
                    OnlineVideoResolver.SanitizeTextOrNull(OnlineVideoResolver.GetJsonString(room, "uname")),
                    IsLive: true,
                    OnlineVideoResolver.FormatViewCount(OnlineVideoResolver.GetJsonLong(room, "online")),
                    UploadedAgo: null,
                    IsAudioOnly: false));
            }
            return results;
        }
    }

    internal static IReadOnlyList<string> ParseSuggestionsJson(string? json, int maxResults) =>
        OnlineVideoResolver.ParseSuggestionsCore(json, maxResults, static (root, results, seen, max) =>
        {
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("result", out JsonElement res) || res.ValueKind != JsonValueKind.Object ||
                !res.TryGetProperty("tag", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (JsonElement tag in tags.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.Object) OnlineVideoResolver.AddSuggestion(results, seen, OnlineVideoResolver.GetJsonString(tag, "value"), max);
                if (results.Count >= max) break;
            }
        });

    private static bool HasRiskVoucher(JsonElement data) =>
        data.TryGetProperty("v_voucher", out JsonElement v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString());

    private static string? FormatDuration(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string[] parts = raw.Trim().Split(':');
        if (parts.Length is not (2 or 3)) return OnlineVideoResolver.SanitizeTextOrNull(raw);
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length == 1 && char.IsAsciiDigit(parts[i][0])) parts[i] = "0" + parts[i];
        }
        return string.Join(':', parts);
    }

    private static string StripHtmlTags(string text) =>
        WebUtility.HtmlDecode(text.Contains('<') ? HtmlTagRegex().Replace(text, string.Empty) : text);

    private static string StripWbiChars(string value)
    {
        if (value.IndexOfAny(['!', '\'', '(', ')', '*']) < 0) return value;
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is not ('!' or '\'' or '(' or ')' or '*')) sb.Append(c);
        }
        return sb.ToString();
    }

    private static async Task<List<OnlineVideoSearchResult>?> FetchSearchPageAsync(
        string query,
        int page,
        HashSet<string> seenIds,
        bool liveOnly,
        bool throwOnFailure,
        CancellationToken ct)
    {
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Session? session = await GetSessionAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
                if (session is null) break;

                string searchType = liveOnly ? "live" : "video";
                string signed = BuildWbiSignedQuery(query, page, PageSize, session.MixinKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), searchType);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(ApiTimeout);
                using var request = CreateRequest($"https://api.bilibili.com/x/web-interface/wbi/search/type?{signed}", session.Cookie);
                using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);

                if (attempt == 0 && response.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    Volatile.Write(ref _session, null);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return throwOnFailure ? throw new InvalidOperationException(RateLimitMessage) : null;
                }
                if (!response.IsSuccessStatusCode) break;

                string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                List<OnlineVideoSearchResult> items = liveOnly
                    ? ParseLiveSearchJson(json, out int apiCode, seenIds)
                    : ParseVideoSearchJson(json, out apiCode, seenIds);
                if (apiCode is -352 or -403 or -412)
                {
                    if (attempt == 0) { Volatile.Write(ref _session, null); continue; }
                    return throwOnFailure ? throw new InvalidOperationException(RateLimitMessage) : null;
                }
                return items;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (InvalidOperationException) when (throwOnFailure) { throw; }
        catch (Exception) when (!throwOnFailure) { return null; }

        return throwOnFailure ? throw new InvalidOperationException(SearchErrorMessage) : null;
    }

    private static async Task<Session?> GetSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        if (!forceRefresh && Volatile.Read(ref _session) is { } cached && now < cached.CookieExpiresUtc && now < cached.KeyExpiresUtc)
        {
            return cached;
        }

        await SessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTime.UtcNow;
            Session? current = Volatile.Read(ref _session);
            if (!forceRefresh && current is not null && now < current.CookieExpiresUtc && now < current.KeyExpiresUtc) return current;

            bool reuseCookie = !forceRefresh && current is not null && now < current.CookieExpiresUtc;
            string? cookie = reuseCookie ? current!.Cookie : null;
            if (cookie is null)
            {
                using JsonDocument? spiDoc = await GetJsonAsync("https://api.bilibili.com/x/frontend/finger/spi", null, ct).ConfigureAwait(false);
                if (!TryGetDataObject(spiDoc, out JsonElement spiData)) return null;
                string? b3 = OnlineVideoResolver.GetJsonString(spiData, "b_3");
                string? b4 = OnlineVideoResolver.GetJsonString(spiData, "b_4");
                if (b3 is null || b4 is null) return null;
                cookie = $"buvid3={b3}; buvid4={b4}";
            }

            using JsonDocument? navDoc = await GetJsonAsync("https://api.bilibili.com/x/web-interface/nav", cookie, ct).ConfigureAwait(false);
            if (!TryGetDataObject(navDoc, out JsonElement navData) ||
                !navData.TryGetProperty("wbi_img", out JsonElement wbi) || wbi.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? imgKey = ExtractKeyStem(OnlineVideoResolver.GetJsonString(wbi, "img_url"));
            string? subKey = ExtractKeyStem(OnlineVideoResolver.GetJsonString(wbi, "sub_url"));
            string mixinKey = imgKey is not null && subKey is not null ? BuildWbiMixinKey(imgKey, subKey) : string.Empty;
            if (mixinKey.Length == 0) return null;

            var updated = new Session(cookie, mixinKey, reuseCookie ? current!.CookieExpiresUtc : now + CookieTtl, now + WbiKeyTtl);
            Volatile.Write(ref _session, updated);
            return updated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Safe.Ignore(ex, "BilibiliSearchClient.GetSessionAsync"); return null; }
        finally { SessionGate.Release(); }
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, string? cookie, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ApiTimeout);
        using var request = CreateRequest(url, cookie);
        using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false))
            : null;
    }

    private static bool TryGetDataObject(JsonDocument? doc, out JsonElement data)
    {
        if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Object)
        {
            return true;
        }
        data = default;
        return false;
    }

    private static string? ExtractKeyStem(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            ? Path.GetFileNameWithoutExtension(uri.AbsolutePath) is { Length: > 0 } stem ? stem : null
            : null;

    private static HttpRequestMessage CreateRequest(string url, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(OnlineVideoResolver.DefaultUserAgent);
        request.Headers.Referrer = new Uri(RefererUrl);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }
}
