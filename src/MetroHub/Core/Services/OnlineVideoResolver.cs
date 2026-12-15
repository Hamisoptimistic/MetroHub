using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Models;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Core.Services;

public sealed record OnlineVideoResolution(string StreamUrl, string Title, bool IsDirect, string? StreamMeta = null, string? ThumbnailUrl = null, string? Duration = null, string? Channel = null, bool IsLive = false, string? AudioStreamUrl = null);

/// <summary>
/// Resolves online video URLs into playable stream URLs using direct media detection or an on-demand,
/// SHA-256 verified yt-dlp helper stored in <see cref="AppPaths.ToolsDir"/>.
/// </summary>
public sealed class OnlineVideoResolver
{
    private const string YtDlpReleaseBaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SelfUpdateInterval = TimeSpan.FromDays(14);
    private static readonly string[] DirectExtensions = [".mp4", ".m3u8", ".webm", ".mkv", ".mov"];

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

    private readonly record struct CacheKey(string Url, int Height);
    private readonly record struct CacheEntry(OnlineVideoResolution Resolution, DateTime ExpiresAtUtc);

    private static readonly SemaphoreSlim _helperGate = new(1, 1);
    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _cache = new();
    private readonly Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? _processRunner;
    private readonly Func<Action<string>?, CancellationToken, Task>? _ensureHelper;
    private int _selfUpdateInFlight;

    internal OnlineVideoResolver(
        Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? processRunner = null,
        Func<Action<string>?, CancellationToken, Task>? ensureHelper = null)
    {
        _processRunner = processRunner;
        _ensureHelper = ensureHelper;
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

        if (IsDirectMediaUrl(trimmedUrl))
        {
            VideoWallpaperLog.Info("Resolve", "Direct", $"r{rid}  stream={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
            return new OnlineVideoResolution(trimmedUrl, DeriveDirectTitle(trimmedUrl), IsDirect: true);
        }

        int normalizedHeight = BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        var key = new CacheKey(trimmedUrl, normalizedHeight);
        if (_cache.TryGetValue(key, out CacheEntry cached) && DateTime.UtcNow < cached.ExpiresAtUtc)
        {
            VideoWallpaperLog.Info("Resolve", "Cache", $"r{rid}  HIT ({normalizedHeight}p)  url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
            return cached.Resolution;
        }

        _cache.TryRemove(key, out _);
        await (_ensureHelper is not null ? _ensureHelper(statusCallback, ct) : EnsureHelperAsync(statusCallback, ct)).ConfigureAwait(false);
        statusCallback?.Invoke("Loading...");

        VideoWallpaperLog.Info("Resolve", "yt-dlp", $"r{rid}  started (height={normalizedHeight})  url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
        var sw = Stopwatch.StartNew();
        ProcessStartInfo psi = BuildResolveStartInfo(trimmedUrl, normalizedHeight);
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

        if (exitCode != 0)
        {
            string stderrSummary = string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr.Trim();
            VideoWallpaperLog.Error(null, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  yt-dlp exit={exitCode}  {sw.ElapsedMilliseconds}ms", $"stderr={stderrSummary}");
            string detail = FirstNonEmptyLine(stderr);
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Video resolution failed (exit code {exitCode.ToString(CultureInfo.InvariantCulture)})."
                : detail);
        }

        OnlineVideoResolution? resolved = ParseYtDlpOutput(stdout, uri!.Host);
        if (resolved is null)
        {
            VideoWallpaperLog.Error(null, "OnlineVideoResolver.ResolveAsync", "Resolve", "Failed", $"r{rid}  parse failed  exit={exitCode}  {sw.ElapsedMilliseconds}ms", $"stdout={stdout.Trim()}", $"stderr={stderr.Trim()}");
            throw new InvalidOperationException("No playable video stream was found for this URL.");
        }

        VideoWallpaperLog.Info(
            "Resolve",
            "OK",
            $"r{rid}  {sw.ElapsedMilliseconds}ms  title=\"{resolved.Title}\"",
            $"stream={VideoWallpaperLog.SummarizeUrl(resolved.StreamUrl)}",
            resolved.StreamMeta is not null ? $"meta={resolved.StreamMeta}" : null);
        _cache[key] = new CacheEntry(resolved, DateTime.UtcNow.Add(CacheTtl));
        return resolved;
    }

    public void Invalidate(string? url = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _cache.Clear();
            return;
        }

        string trimmed = url.Trim();
        foreach (CacheKey key in _cache.Keys)
        {
            if (string.Equals(key.Url, trimmed, StringComparison.Ordinal))
            {
                _cache.TryRemove(key, out _);
            }
        }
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

                var psi = new ProcessStartInfo
                {
                    FileName = AppPaths.YtDlpExePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("-U");

                var (exitCode, _, _) = _processRunner is not null
                    ? await _processRunner(psi, CancellationToken.None).ConfigureAwait(false)
                    : await RunProcessAsync(psi, TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);

                VideoWallpaperLog.Info("Helper", "Update", $"yt-dlp self-update exit={exitCode}");
                if (exitCode == 0)
                {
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
            }
            catch (Exception ex)
            {
                VideoWallpaperLog.Error(ex, "OnlineVideoResolver.SelfUpdate", "Helper", "Update", "yt-dlp self-update failed");
            }
            finally
            {
                Interlocked.Exchange(ref _selfUpdateInFlight, 0);
            }
        }).FireAndForget("OnlineVideoResolver.SelfUpdate");
    }

    private static async Task EnsureHelperAsync(Action<string>? statusCallback, CancellationToken ct)
    {
        if (HasHelperBinary())
        {
            return;
        }

        await _helperGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasHelperBinary())
            {
                return;
            }

            statusCallback?.Invoke("Setting up...");
            VideoWallpaperLog.Info("Helper", "Download", "yt-dlp.exe missing; downloading latest release");
            Directory.CreateDirectory(AppPaths.ToolsDir);

            string id = Guid.NewGuid().ToString("N");
            string tempExe = Path.Combine(AppPaths.ToolsDir, $"yt-dlp.exe.{id}.tmp");
            string tempSums = Path.Combine(AppPaths.ToolsDir, $"SHA2-256SUMS.{id}.tmp");
            HttpClient client = GetDownloadHttpClient();

            try
            {
                await DownloadToFileAsync(client, YtDlpReleaseBaseUrl + "yt-dlp.exe", tempExe, ct).ConfigureAwait(false);
                await DownloadToFileAsync(client, YtDlpReleaseBaseUrl + "SHA2-256SUMS", tempSums, ct).ConfigureAwait(false);

                string sums = await File.ReadAllTextAsync(tempSums, ct).ConfigureAwait(false);
                if (!VerifySha256Sums(sums, tempExe))
                {
                    VideoWallpaperLog.Error(null, "OnlineVideoResolver.EnsureHelperAsync", "Helper", "Verify", "yt-dlp.exe SHA-256 verification failed");
                    throw new InvalidOperationException("yt-dlp download failed checksum verification.");
                }

                File.Move(tempExe, AppPaths.YtDlpExePath, overwrite: true);
                VideoWallpaperLog.Info("Helper", "Ready", $"yt-dlp.exe verified at {AppPaths.YtDlpExePath}");
            }
            finally
            {
                Safe.TryIgnore(() => { if (File.Exists(tempExe)) File.Delete(tempExe); }, "OnlineVideoResolver.DeleteTempExe");
                Safe.TryIgnore(() => { if (File.Exists(tempSums)) File.Delete(tempSums); }, "OnlineVideoResolver.DeleteTempSums");
            }
        }
        finally
        {
            _helperGate.Release();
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

    private static ProcessStartInfo BuildResolveStartInfo(string url, int normalizedHeight)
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
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(title)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("META:vcodec=%(vcodec)s acodec=%(acodec)s %(width)sx%(height)s@%(fps)s proto=%(protocol)s ext=%(ext)s live=%(is_live)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("THUMB:%(thumbnail)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("INFO:%(duration_string)s\t%(channel,uploader)s\t%(is_live)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("REQ0:%(requested_formats.0.vcodec)s|%(requested_formats.0.acodec)s|%(requested_formats.0.url)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("REQ1:%(requested_formats.1.vcodec)s|%(requested_formats.1.acodec)s|%(requested_formats.1.url)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("URL:%(url)s");
        HardwareVideoCapabilities caps = HardwareVideoCapabilities.GetEffectiveCurrent();
        psi.ArgumentList.Add("-S");
        psi.ArgumentList.Add(BuildFormatSort(normalizedHeight, caps));
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(BuildFormatSelector(caps, normalizedHeight));
        psi.ArgumentList.Add(url);
        return psi;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo psi,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using Process process = Process.Start(psi)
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

    internal static bool IsDirectMediaUrl(string? url)
    {
        if (!TryParseHttpUri(url, out _, out Uri? uri))
        {
            return false;
        }

        string path = uri!.AbsolutePath;
        foreach (string ext in DirectExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    internal static string BuildFormatSelector(HardwareVideoCapabilities caps) =>
        BuildFormatSelector(caps, maxHeight: 1080);

    internal static string BuildFormatSelector(HardwareVideoCapabilities caps, int maxHeight)
    {
        int normalizedHeight = BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        string codecExclusions = string.Empty;
        if (!caps.CanHardwareDecodeAv1)
        {
            codecExclusions += "[vcodec!^=av01]";
        }
        if (!caps.CanHardwareDecodeHevc)
        {
            codecExclusions += "[vcodec!^=hev1][vcodec!^=hvc1]";
        }

        string noVpExclusions = "[vcodec!^=vp]" + codecExclusions;
        const string audioSelector = "bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio";
        string videoBase = $"bestvideo[protocol^=m3u8]{noVpExclusions}/bestvideo{noVpExclusions}";
        string baseSelector =
            $"best[protocol^=m3u8][acodec!=none][height>=720]{noVpExclusions}" +
            $"/({videoBase})+({audioSelector})" +
            $"/{videoBase}" +
            $"/best{noVpExclusions}" +
            "/best";

        if (normalizedHeight <= 1080 || !caps.CanPlayWebmVp9)
        {
            return baseSelector;
        }

        string h = normalizedHeight.ToString(CultureInfo.InvariantCulture);
        string av1Hi = caps.CanHardwareDecodeAv1
            ? $"bestvideo[height>1080][height<={h}][ext=mp4][vcodec^=av01]/"
            : string.Empty;
        string videoHi =
            $"bestvideo[height>1080][height<={h}][protocol^=m3u8]{noVpExclusions}" +
            $"/{av1Hi}bestvideo[height>1080][height<={h}][ext=webm][vcodec^=vp]";
        return
            $"best[protocol^=m3u8][acodec!=none][height>1080][height<={h}]{noVpExclusions}" +
            $"/({videoHi})+({audioSelector})" +
            $"/{baseSelector}";
    }

    internal static string BuildFormatSort(int maxHeight) =>
        BuildFormatSort(maxHeight, HardwareVideoCapabilities.GetEffectiveCurrent());

    internal static string BuildFormatSort(int maxHeight, HardwareVideoCapabilities caps)
    {
        int normalizedHeight = BackdropCatalog.NormalizeOnlineVideoHeight(maxHeight);
        string h = normalizedHeight.ToString(CultureInfo.InvariantCulture);
        if (normalizedHeight > 1080 && caps.CanPlayWebmVp9)
        {
            return $"res:{h},hdr:sdr,fps:60";
        }

        return caps.CanHardwareDecodeAv1
            ? $"res:{h},fps:60,proto:m3u8,ext:mp4"
            : $"res:{h},vcodec:h264,proto:m3u8,fps:60,ext:mp4";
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

        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actualHash = Convert.ToHexString(hash);
        return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    internal static OnlineVideoResolution? ParseYtDlpOutput(string? stdout, string fallbackTitle)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        string? title = null;
        string? reqVideoUrl = null;
        string? reqAudioUrl = null;
        string? taggedUrl = null;
        string? bareStreamUrl = null;
        string? bareAudioUrl = null;
        string? streamMeta = null;
        string? thumbnailUrl = null;
        string? duration = null;
        string? channel = null;
        bool? infoIsLive = null;
        foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("META:", StringComparison.Ordinal))
            {
                streamMeta ??= line["META:".Length..].Trim();
            }
            else if (line.StartsWith("THUMB:", StringComparison.Ordinal))
            {
                thumbnailUrl ??= NormalizeYtDlpField(line["THUMB:".Length..]);
            }
            else if (line.StartsWith("INFO:", StringComparison.Ordinal))
            {
                string[] parts = line["INFO:".Length..].Split('\t');
                if (parts.Length > 0)
                {
                    duration ??= NormalizeYtDlpField(parts[0]);
                }
                if (parts.Length > 1)
                {
                    channel ??= NormalizeYtDlpField(parts[1]);
                }
                if (parts.Length > 2 &&
                    bool.TryParse(NormalizeYtDlpField(parts[2]), out bool parsedLive))
                {
                    infoIsLive ??= parsedLive;
                }
            }
            else if (line.StartsWith("REQ0:", StringComparison.Ordinal) || line.StartsWith("REQ1:", StringComparison.Ordinal))
            {
                string[] parts = line["REQ0:".Length..].Split('|', 3);
                if (parts.Length == 3 &&
                    TryParseHttpUri(NormalizeYtDlpField(parts[2]), out string validReqUrl, out _))
                {
                    if (NormalizeYtDlpField(parts[0]) is not null)
                    {
                        reqVideoUrl ??= validReqUrl;
                    }
                    else if (NormalizeYtDlpField(parts[1]) is not null)
                    {
                        reqAudioUrl ??= validReqUrl;
                    }
                }
            }
            else if (line.StartsWith("URL:", StringComparison.Ordinal))
            {
                if (TryParseHttpUri(NormalizeYtDlpField(line["URL:".Length..]), out string validTaggedUrl, out _))
                {
                    taggedUrl ??= validTaggedUrl;
                }
            }
            else if (TryParseHttpUri(line, out string validUrl, out _))
            {
                if (bareStreamUrl is null)
                {
                    bareStreamUrl = validUrl;
                }
                else
                {
                    bareAudioUrl ??= validUrl;
                }
            }
            else
            {
                title ??= line;
            }
        }

        string? streamUrl = reqVideoUrl ?? taggedUrl ?? bareStreamUrl;
        if (streamUrl is null)
        {
            return null;
        }

        string? audioStreamUrl = reqAudioUrl ?? (reqVideoUrl is null && taggedUrl is null ? bareAudioUrl : null);
        string effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (string.IsNullOrWhiteSpace(fallbackTitle) ? "Online Video" : fallbackTitle);
        bool isLive = infoIsLive ?? HasLiveTrueInMeta(streamMeta);
        return new OnlineVideoResolution(
            streamUrl,
            effectiveTitle,
            IsDirect: false,
            streamMeta,
            thumbnailUrl,
            duration,
            channel,
            isLive,
            audioStreamUrl);
    }

    private static string? NormalizeYtDlpField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private static bool HasLiveTrueInMeta(string? streamMeta)
    {
        if (string.IsNullOrWhiteSpace(streamMeta))
        {
            return false;
        }

        foreach (string token in streamMeta.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, "live=true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
                return height;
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

        string actualLabel = actualHeight == 2160 ? "4K" : $"{actualHeight}p";
        return !caps.CanHardwareDecodeAv1 && actualHeight >= 1080
            ? $"Playing {actualLabel} (highest GPU-supported stream)"
            : $"Playing {actualLabel} (highest available)";
    }

    private static bool HasHelperBinary()
    {
        string path = AppPaths.YtDlpExePath;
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
