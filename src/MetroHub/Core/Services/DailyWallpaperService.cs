using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace MetroHub.Core.Services;

/// <summary>
/// Provides asynchronous, non-blocking daily wallpaper acquisition and disk caching
/// for Bing Wallpaper of the Day and Windows Spotlight (Peapix).
/// All network and image decoding occurs off the main UI thread.
/// </summary>
public sealed class DailyWallpaperService
{
    private static readonly Lazy<DailyWallpaperService> _instance = new(() => new DailyWallpaperService());
    public static DailyWallpaperService Instance => _instance.Value;

    private static string CacheDirectory => AppPaths.WallpapersCacheDir;

    private DailyWallpaperService()
    {
        EnsureCacheDirectory();
        PruneOldCacheFiles();
    }

    private static void EnsureCacheDirectory()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory))
            {
                Directory.CreateDirectory(CacheDirectory);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "DailyWallpaperService.EnsureCacheDirectory");
        }
    }

    /// <summary>
    /// Returns the current user's culture market name (e.g. "en-US", "en-IN", "de-DE").
    /// </summary>
    public static string GetCurrentMarket()
    {
        try
        {
            var culture = CultureInfo.CurrentCulture;
            if (!string.IsNullOrWhiteSpace(culture.Name) && culture.Name.Contains('-'))
            {
                return culture.Name;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "DailyWallpaperService.GetCurrentMarket");
        }
        return "en-US";
    }

    /// <summary>
    /// Returns the current user's two-letter ISO country code (e.g. "us", "in", "gb").
    /// </summary>
    public static string GetCurrentCountryCode()
    {
        try
        {
            var region = RegionInfo.CurrentRegion;
            if (!string.IsNullOrWhiteSpace(region.TwoLetterISORegionName))
            {
                return region.TwoLetterISORegionName.ToLowerInvariant();
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "DailyWallpaperService.GetCurrentCountryCode");
        }
        return "us";
    }

    /// <summary>
    /// Returns the effective local calendar date for daily wallpapers, shifted by a 2-minute
    /// midnight buffer (12:02 AM local) to avoid exact 00:00:00 server rollover races.
    /// </summary>
    public static DateTime GetEffectiveDailyDate(DateTime localNow) => localNow.AddMinutes(-2).Date;

    /// <summary>
    /// Evaluates whether a newly fetched feed URL represents a fresh wallpaper or a lagged yesterday feed.
    /// </summary>
    internal static bool IsNewDailyImageUrl(string? fetchedUrl, string? savedUrl) =>
        !string.IsNullOrWhiteSpace(fetchedUrl) &&
        !string.Equals(fetchedUrl, savedUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asynchronously retrieves today's Bing 4K wallpaper.
    /// Checks local disk cache + last URL state first; avoids locking onto yesterday's image if server lags behind midnight.
    /// </summary>
    public Task<(string? FilePath, bool IsConfirmedToday)> GetBingDailyWallpaperAsync(CancellationToken ct = default)
    {
        string market = GetCurrentMarket();
        return GetDailyWallpaperCoreAsync(
            feedKey: "bing",
            regionTag: market,
            fetchImageUrlAsync: async token =>
            {
                string? url = await FetchBingImageUrlAsync($"https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=1&mkt={market}", token);
                if (string.IsNullOrEmpty(url) && !string.Equals(market, "en-US", StringComparison.OrdinalIgnoreCase))
                {
                    url = await FetchBingImageUrlAsync("https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=1&mkt=en-US", token);
                }
                return url;
            },
            logContext: "DailyWallpaperService.GetBingWallpaperAsync",
            ct);
    }

    private static async Task<string?> FetchBingImageUrlAsync(string apiUrl, CancellationToken ct)
    {
        using var response = await HttpHelper.Client.GetAsync(apiUrl, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode) return null;

        string json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("images", out var images) || images.GetArrayLength() == 0)
        {
            return null;
        }

        var firstImage = images[0];
        if (firstImage.TryGetProperty("urlbase", out var urlBaseProp))
        {
            string? urlBase = urlBaseProp.GetString();
            if (!string.IsNullOrWhiteSpace(urlBase))
            {
                // Bing standard 4K UHD image format
                return $"https://www.bing.com{urlBase}_UHD.jpg";
            }
        }

        if (firstImage.TryGetProperty("url", out var urlProp))
        {
            string? url = urlProp.GetString();
            if (!string.IsNullOrWhiteSpace(url))
            {
                return $"https://www.bing.com{url}";
            }
        }

        return null;
    }

    /// <summary>
    /// Asynchronously retrieves today's Windows Spotlight 4K image via Peapix Spotlight API.
    /// Checks local disk cache + last URL state first; avoids locking onto yesterday's image if server lags behind midnight.
    /// </summary>
    public Task<(string? FilePath, bool IsConfirmedToday)> GetSpotlightDailyWallpaperAsync(CancellationToken ct = default)
    {
        string country = GetCurrentCountryCode();
        return GetDailyWallpaperCoreAsync(
            feedKey: "spotlight",
            regionTag: country,
            fetchImageUrlAsync: async token =>
            {
                string? url = await FetchPeapixImageUrlAsync($"https://peapix.com/spotlight/feed?country={country}&n=1", token);
                if (string.IsNullOrEmpty(url) && !string.Equals(country, "us", StringComparison.OrdinalIgnoreCase))
                {
                    url = await FetchPeapixImageUrlAsync("https://peapix.com/spotlight/feed?country=us&n=1", token);
                }
                return url;
            },
            logContext: "DailyWallpaperService.GetSpotlightWallpaperAsync",
            ct);
    }

    private static async Task<(string? FilePath, bool IsConfirmedToday)> GetDailyWallpaperCoreAsync(
        string feedKey,
        string regionTag,
        Func<CancellationToken, Task<string?>> fetchImageUrlAsync,
        string logContext,
        CancellationToken ct)
    {
        return await Task.Run(async () =>
        {
            EnsureCacheDirectory();
            string dateKey = GetEffectiveDailyDate(DateTime.Now).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string cachePath = Path.Combine(CacheDirectory, $"{feedKey}_{dateKey}_{regionTag}.jpg");
            string statePath = Path.Combine(CacheDirectory, $"{feedKey}_state.txt");
            var (savedDate, savedUrl) = ReadFeedState(statePath);

            // 1. Instant cache hit only if today's date was already confirmed with a fresh URL
            if (string.Equals(savedDate, dateKey, StringComparison.Ordinal) &&
                File.Exists(cachePath) &&
                new FileInfo(cachePath).Length > 20_000)
            {
                return (cachePath, true);
            }

            // 2. Fetch feed metadata (~500 bytes)
            string? imageUrl = null;
            try
            {
                imageUrl = await fetchImageUrlAsync(ct);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, logContext + ".Metadata");
            }

            // 3. Download only if the server actually returned a new image URL (or no fallback file exists)
            string pattern = $"{feedKey}_*.jpg";
            if (!string.IsNullOrEmpty(imageUrl))
            {
                bool isNewImage = IsNewDailyImageUrl(imageUrl, savedUrl);
                string? existingCached = GetNewestCachedWallpaper(pattern);

                if (!isNewImage && existingCached != null)
                {
                    // Server still serves yesterday's image: reuse existing cache and keep today pending for retry
                    return (existingCached, false);
                }

                bool downloaded = await HttpHelper.DownloadFileAsync(imageUrl, cachePath, minimumBytes: 20_000, ct: ct);
                if (downloaded)
                {
                    if (isNewImage)
                    {
                        WriteFeedState(statePath, dateKey, imageUrl);
                    }
                    PruneOldCacheFiles();
                    return (cachePath, isNewImage);
                }
            }

            // 4. Offline / download failure fallback
            return (GetNewestCachedWallpaper(pattern), false);
        }, ct).ConfigureAwait(false);
    }

    private static (string? DateKey, string? ImageUrl) ReadFeedState(string statePath)
    {
        try
        {
            if (!File.Exists(statePath)) return (null, null);
            string[] lines = File.ReadAllLines(statePath);
            string? date = lines.Length > 0 ? lines[0].Trim() : null;
            string? url = lines.Length > 1 ? lines[1].Trim() : null;
            return (date, url);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "DailyWallpaperService.ReadFeedState");
            return (null, null);
        }
    }

    private static void WriteFeedState(string statePath, string dateKey, string imageUrl)
    {
        try
        {
            File.WriteAllLines(statePath, [dateKey, imageUrl]);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "DailyWallpaperService.WriteFeedState");
        }
    }

    private static async Task<string?> FetchPeapixImageUrlAsync(string apiUrl, CancellationToken ct)
    {
        using var response = await HttpHelper.Client.GetAsync(apiUrl, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode) return null;

        string json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
        {
            return null;
        }

        var first = root[0];
        // "imageUrl" contains the uncompressed 4K master asset
        if (first.TryGetProperty("imageUrl", out var imgProp) && !string.IsNullOrWhiteSpace(imgProp.GetString()))
        {
            return imgProp.GetString();
        }

        // Fallback to fullUrl (1080p)
        if (first.TryGetProperty("fullUrl", out var fullProp) && !string.IsNullOrWhiteSpace(fullProp.GetString()))
        {
            return fullProp.GetString();
        }

        return null;
    }

    private static readonly Lazy<bool> _isWebpSupported = new(() =>
    {
        try
        {
            // Probe for WIC WebP decoder using a minimal 1x1 WebP RIFF byte array (30 bytes)
            byte[] dummyWebp = Convert.FromBase64String("UklGRiQAAABXRUJQVlA4IBgAAAAwAQCdASoBAAEAAQAcJaQAA3AA/v3AgAA=");
            using var ms = new MemoryStream(dummyWebp);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.None);
            return decoder != null;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "DailyWallpaperService.IsWebpSupportedProbe");
            return false;
        }
    });

    /// <summary>
    /// Indicates whether Windows has an active WIC WebP decoder registered.
    /// </summary>
    public static bool IsWebpSupported => _isWebpSupported.Value;

    private static readonly FrozenSet<string> _videoExtensions = new[]
    {
        ".mp4", ".m4v", ".mp4v",
        ".webm",
        ".mkv",
        ".mov", ".qt",
        ".avi", ".divx", ".xvid",
        ".wmv", ".asf",
        ".flv", ".f4v",
        ".ogv", ".ogg", ".ogm",
        ".ts", ".mts", ".m2ts",
        ".vob",
        ".mpg", ".mpeg", ".m1v", ".m2v", ".mpv",
        ".3gp", ".3g2",
        ".rm", ".rmvb"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _videoExtensionsLookup =
        _videoExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    public const string VideoExtensionsFilter =
        "*.mp4;*.m4v;*.mp4v;*.webm;*.mkv;*.mov;*.qt;*.avi;*.divx;*.xvid;*.wmv;*.asf;*.flv;*.f4v;*.ogv;*.ogg;*.ogm;*.ts;*.mts;*.m2ts;*.vob;*.mpg;*.mpeg;*.m1v;*.m2v;*.mpv;*.3gp;*.3g2;*.rm;*.rmvb";

    /// <summary>
    /// Builds the OpenFileDialog filter string, dynamically enabling .webp if supported by the OS.
    /// </summary>
    public static string GetWallpaperFileDialogFilter()
    {
        string imgExts = IsWebpSupported
            ? "*.png;*.jpg;*.jpeg;*.bmp;*.webp"
            : "*.png;*.jpg;*.jpeg;*.bmp";

        return $"All Supported Media ({imgExts};{VideoExtensionsFilter})|{imgExts};{VideoExtensionsFilter}|" +
               $"Video Files ({VideoExtensionsFilter})|{VideoExtensionsFilter}|" +
               $"Image Files ({imgExts})|{imgExts}|" +
               "All Files (*.*)|*.*";
    }

    /// <summary>
    /// Checks if a file path is any known video wallpaper format.
    /// Zero-allocation extension check using FrozenSet AlternateLookup on ReadOnlySpan.
    /// </summary>
    public static bool IsVideoWallpaper(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        ReadOnlySpan<char> span = path.AsSpan();
        int dotIndex = span.LastIndexOf('.');
        if (dotIndex < 0) return false;

        return _videoExtensionsLookup.Contains(span[dotIndex..]);
    }

    /// <summary>
    /// Decodes a wallpaper off-thread with capped display resolution and granular error classification.
    /// Only downscales if original image width exceeds screen target budget; never upscales smaller images.
    /// </summary>
    public static BitmapImage? TryLoadWallpaper(string path, double screenWidth, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "File not found.";
            return null;
        }

        // Cap decode width: decode at screen width (e.g. 1920, 2560, or 3840), never upscale if smaller.
        int targetBudget = (int)Math.Clamp(screenWidth, 1280, 3840);

        try
        {
            // 1. Read header dimensions first (fast, negligible memory, no full pixel decode).
            int originalWidth = 0;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var frame = BitmapFrame.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                originalWidth = frame.PixelWidth;
            }
            catch (Exception ex)
            {
                // If header probing fails, fall back to standard decode
                Safe.Ignore(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage.HeaderProbe");
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad; // Release file handle immediately
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // Don't hold hidden ref in WPF cache

            // Only downscale if original is wider than screen target budget.
            // Never upscale smaller images (e.g. 720p or 1080p), preventing memory bloat.
            if (originalWidth > targetBudget)
            {
                bmp.DecodePixelWidth = targetBudget;
            }

            bmp.EndInit();
            bmp.Freeze(); // Immutable, thread-safe Freezable per Rule 3
            return bmp;
        }
        catch (NotSupportedException ex)
        {
            Safe.Log(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage.NotSupported");
            error = path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                ? "WebP isn't supported on this Windows install. Convert to PNG or JPG."
                : "That image format isn't supported on this Windows install.";
            return null;
        }
        catch (FileFormatException ex)
        {
            Safe.Log(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage.FileFormat");
            error = "That file appears to be corrupt.";
            return null;
        }
        catch (OutOfMemoryException ex)
        {
            Safe.Log(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage.OutOfMemory");
            error = "That image is too large to use as a wallpaper.";
            return null;
        }
        catch (IOException ex)
        {
            Safe.Log(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage.IO");
            error = "Can't read that file. Is it open in another app?";
            return null;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "DailyWallpaperService.LoadOptimizedWallpaperImage");
            error = "Couldn't load that image.";
            return null;
        }
    }

    /// <summary>
    /// Asynchronously decodes wallpaper off-thread with specific error messaging and cancellation support.
    /// </summary>
    public static async Task<(BitmapImage? Image, string? Error)> TryLoadWallpaperAsync(
        string filePath,
        double screenWidth = 1920,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bmp = TryLoadWallpaper(filePath, screenWidth, out var err);
            ct.ThrowIfCancellationRequested();
            return (bmp, err);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously decodes an image off the UI thread into a frozen, thread-safe BitmapSource.
    /// This prevents any frame drops or hitching on the main UI thread during image parsing.
    /// </summary>
    public static async Task<BitmapSource?> LoadFrozenBitmapAsync(
        string filePath,
        int decodeWidth = 1920,
        CancellationToken ct = default)
    {
        var (bmp, _) = await TryLoadWallpaperAsync(filePath, decodeWidth, ct).ConfigureAwait(false);
        return bmp;
    }

    private static string? GetNewestCachedWallpaper(string searchPattern)
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return null;

            var dir = new DirectoryInfo(CacheDirectory);
            var file = dir.GetFiles(searchPattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault(f => f.Length > 20_000);

            return file?.FullName;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "DailyWallpaperService.GetNewestCachedWallpaper");
            return null;
        }
    }

    private static void PruneOldCacheFiles()
    {
        Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(CacheDirectory)) return;

                var dir = new DirectoryInfo(CacheDirectory);
                var cutoff = DateTime.UtcNow.AddDays(-5);

                foreach (var file in dir.GetFiles("*.jpg"))
                {
                    if (file.LastWriteTimeUtc < cutoff)
                    {
                        try { file.Delete(); } catch (Exception ex) { Safe.Ignore(ex, "DailyWallpaperService.PruneOldCacheFiles.Delete"); }
                    }
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "DailyWallpaperService.PruneOldCacheFiles");
            }
        }).FireAndForget("DailyWallpaperService.PruneOldCacheFiles");
    }
}
