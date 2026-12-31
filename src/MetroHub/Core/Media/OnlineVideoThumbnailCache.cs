using System;
using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

/// <summary>
/// Disk-backed thumbnail fetcher and decoder for online video history cards.
/// </summary>
public static class OnlineVideoThumbnailCache
{
    private const int ThumbnailDecodeWidth = 320;
    private const int JpegQuality = 85;
    private const int MaxThumbnailBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(10);

    public static string GetCachePath(string videoUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoUrl);
        string normalized = videoUrl.Trim().ToLowerInvariant();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return Path.Combine(AppPaths.CacheDir, "video_thumbs", $"{hash}.jpg");
    }

    public static Task<BitmapImage?> GetOrDownloadAsync(
        string videoUrl,
        string? thumbnailUrl,
        CancellationToken ct = default) =>
        GetOrDownloadAsync(videoUrl, thumbnailUrl, httpClient: null, ct);

    public static Task<BitmapImage?> GetInMemoryAsync(
        string? thumbnailUrl,
        CancellationToken ct = default) =>
        GetInMemoryAsync(thumbnailUrl, httpClient: null, decodeWidth: ThumbnailDecodeWidth, ct);

    public static Task<BitmapImage?> GetInMemoryAsync(
        string? thumbnailUrl,
        int decodeWidth,
        CancellationToken ct = default) =>
        GetInMemoryAsync(thumbnailUrl, httpClient: null, decodeWidth, ct);

    internal static Task<BitmapImage?> GetInMemoryAsync(
        string? thumbnailUrl,
        HttpClient? httpClient,
        CancellationToken ct = default) =>
        GetInMemoryAsync(thumbnailUrl, httpClient, ThumbnailDecodeWidth, ct);

    internal static Task<BitmapImage?> GetInMemoryAsync(
        string? thumbnailUrl,
        HttpClient? httpClient,
        int decodeWidth,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return !TryParseHttpUri(thumbnailUrl, out Uri? thumbUri)
            ? Task.FromResult<BitmapImage?>(null)
            : Task.Run(() => DownloadAndCacheAsync(thumbUri!, cachePath: null, httpClient, decodeWidth, ct), ct);
    }

    internal static async Task<BitmapImage?> GetOrDownloadAsync(
        string videoUrl,
        string? thumbnailUrl,
        HttpClient? httpClient,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoUrl))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();
        string cachePath = GetCachePath(videoUrl);

        return await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(cachePath))
            {
                BitmapImage? cached = TryDecodeFromFile(cachePath);
                if (cached is not null)
                {
                    return cached;
                }

                Safe.TryIgnore(() =>
                {
                    if (File.Exists(cachePath))
                    {
                        File.Delete(cachePath);
                    }
                }, "OnlineVideoThumbnailCache.DeleteCorruptCache");
            }

            if (!TryParseHttpUri(thumbnailUrl, out Uri? thumbUri))
            {
                return null;
            }

            return await DownloadAndCacheAsync(thumbUri!, cachePath, httpClient, ThumbnailDecodeWidth, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public static void DeleteCachedThumbnail(string? videoUrl)
    {
        if (string.IsNullOrWhiteSpace(videoUrl))
        {
            return;
        }

        Safe.TryIgnore(() =>
        {
            string cachePath = GetCachePath(videoUrl);
            if (File.Exists(cachePath))
            {
                File.Delete(cachePath);
            }
        }, "OnlineVideoThumbnailCache.DeleteCachedThumbnail");
    }

    private static BitmapImage? TryDecodeFromFile(string cachePath)
    {
        try
        {
            using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length == 0)
            {
                return null;
            }

            return TryDecodeFrozenBitmap(fs);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoThumbnailCache.TryDecodeFromFile");
            return null;
        }
    }

    private static async Task<BitmapImage?> DownloadAndCacheAsync(
        Uri thumbUri,
        string? cachePath,
        HttpClient? httpClient,
        int decodeWidth,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DownloadTimeout);

            HttpClient client = httpClient ?? HttpHelper.Client;
            using var request = new HttpRequestMessage(HttpMethod.Get, thumbUri);
            if (thumbUri.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(thumbUri.Host, "hdslb.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Referrer = new Uri("https://www.bilibili.com/");
            }

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxThumbnailBytes)
            {
                return null;
            }

            await using Stream responseStream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            using var bufferStream = new MemoryStream();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                long totalBytes = 0;
                int read;
                while ((read = await responseStream.ReadAsync(buffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxThumbnailBytes)
                    {
                        return null;
                    }

                    bufferStream.Write(buffer.AsSpan(0, read));
                }

                if (totalBytes == 0)
                {
                    return null;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bufferStream.Position = 0;
            BitmapImage? decoded = TryDecodeFrozenBitmap(bufferStream, decodeWidth);
            if (decoded is null)
            {
                return null;
            }

            if (cachePath is not null)
            {
                SaveJpegAtomically(decoded, cachePath);
            }
            return decoded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoThumbnailCache.DownloadAndCacheAsync");
            return null;
        }
    }

    private static BitmapImage? TryDecodeFrozenBitmap(Stream stream, int decodeWidth = ThumbnailDecodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            // StreamSource bypasses WPF's URI ImagingCache and avoids holding open file handles on corrupt decode failure.
            bmp.StreamSource = stream;
            bmp.DecodePixelWidth = decodeWidth > 0 ? decodeWidth : ThumbnailDecodeWidth;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "OnlineVideoThumbnailCache.TryDecodeFrozenBitmap");
            return null;
        }
    }

    private static void SaveJpegAtomically(BitmapImage bitmap, string cachePath)
    {
        string? dir = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
            }

            File.Move(tmpPath, cachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "OnlineVideoThumbnailCache.SaveJpegAtomically");
        }
        finally
        {
            Safe.TryIgnore(() =>
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }, "OnlineVideoThumbnailCache.DeleteTemp");
        }
    }

    private static bool TryParseHttpUri(string? url, out Uri? uri)
    {
        string trimmed = url?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || !Uri.TryCreate(trimmed, UriKind.Absolute, out uri))
        {
            uri = null;
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }
}
