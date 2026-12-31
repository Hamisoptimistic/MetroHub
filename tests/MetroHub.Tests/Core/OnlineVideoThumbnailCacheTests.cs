using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Services;
using Xunit;

using MetroHub.Core.Media;

namespace MetroHub.Tests;

[Collection("StorageTests")]
public sealed class OnlineVideoThumbnailCacheTests : IDisposable
{
    private readonly string _sandboxDir;
    private readonly string? _previousAppDataDir;

    public OnlineVideoThumbnailCacheTests()
    {
        _previousAppDataDir = AppPaths.CustomAppDataDir;
        _sandboxDir = Path.Combine(Path.GetTempPath(), "MetroHub_ThumbCacheTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
        AppPaths.CustomAppDataDir = _sandboxDir;
    }

    public void Dispose()
    {
        AppPaths.CustomAppDataDir = _previousAppDataDir;
        try
        {
            if (Directory.Exists(_sandboxDir))
            {
                Directory.Delete(_sandboxDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static byte[] CreatePngBytes(int width, int height)
    {
        int stride = width * 4;
        byte[] pixels = new byte[height * stride];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x20;
            pixels[i + 1] = 0x80;
            pixels[i + 2] = 0xE0;
            pixels[i + 3] = 0xFF;
        }

        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        source.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void GetCachePath_IsolatesUnderAppPathsSandboxAndNormalizesUrl()
    {
        const string expectedHash = "530b87cf0364d51eee0ab8932fd82204f26671c32a84c72bf722096e0086a11d";
        string expectedPath = Path.Combine(_sandboxDir, "cache", "video_thumbs", $"{expectedHash}.jpg");

        Assert.Equal(expectedPath, OnlineVideoThumbnailCache.GetCachePath("https://youtube.com/watch?v=abc"));
        Assert.Equal(expectedPath, OnlineVideoThumbnailCache.GetCachePath("  HTTPS://YouTube.com/Watch?v=ABC  "));
    }

    [Fact]
    public async Task GetOrDownloadAsync_DownloadsDownscalesTo320FrozenAndCachesJpegOnDisk()
    {
        const string videoUrl = "https://youtube.com/watch?v=valid";
        byte[] pngBytes = CreatePngBytes(640, 360);
        var downloadHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(pngBytes)
        });

        using var downloadClient = new HttpClient(downloadHandler);
        BitmapImage? downloaded = await OnlineVideoThumbnailCache.GetOrDownloadAsync(
            videoUrl,
            "https://img.example.com/thumb.png",
            downloadClient);

        Assert.NotNull(downloaded);
        Assert.True(downloaded.IsFrozen);
        Assert.Equal(320, downloaded.PixelWidth);
        Assert.Equal(180, downloaded.PixelHeight);

        string cachePath = OnlineVideoThumbnailCache.GetCachePath(videoUrl);
        Assert.True(File.Exists(cachePath));
        byte[] cachedBytes = await File.ReadAllBytesAsync(cachePath);
        Assert.True(cachedBytes.Length > 2);
        Assert.Equal(0xFF, cachedBytes[0]);
        Assert.Equal(0xD8, cachedBytes[1]);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cachePath)!, "*.tmp"));

        // Subsequent call must serve from disk cache without needing network/thumbnailUrl.
        var failingHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var failingClient = new HttpClient(failingHandler);
        BitmapImage? fromDisk = await OnlineVideoThumbnailCache.GetOrDownloadAsync(videoUrl, null, failingClient);
        Assert.NotNull(fromDisk);
        Assert.True(fromDisk.IsFrozen);
        Assert.Equal(320, fromDisk.PixelWidth);
        Assert.Equal(180, fromDisk.PixelHeight);
    }

    [Fact]
    public async Task GetOrDownloadAsync_CorruptCacheFile_DeletesFileAndReturnsNullWhenNoThumbnailUrl()
    {
        const string videoUrl = "https://youtube.com/watch?v=corrupt";
        string cachePath = OnlineVideoThumbnailCache.GetCachePath(videoUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        await File.WriteAllBytesAsync(cachePath, Encoding.UTF8.GetBytes("not-a-valid-image"));

        BitmapImage? result = await OnlineVideoThumbnailCache.GetOrDownloadAsync(videoUrl, null);

        Assert.Null(result);
        Assert.False(File.Exists(cachePath));
    }

    [Fact]
    public async Task GetOrDownloadAsync_MissingInvalidOversizedOrHttpError_ReturnsNullCleanly()
    {
        Assert.Null(await OnlineVideoThumbnailCache.GetOrDownloadAsync("https://cdn.example.com/loop.mp4", null));
        Assert.Null(await OnlineVideoThumbnailCache.GetOrDownloadAsync("https://youtu.be/invalidscheme", "ftp://img.example.com/a.jpg"));

        var notFoundHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var notFoundClient = new HttpClient(notFoundHandler))
        {
            Assert.Null(await OnlineVideoThumbnailCache.GetOrDownloadAsync(
                "https://youtu.be/missing404",
                "https://img.example.com/missing.jpg",
                notFoundClient));
        }

        var oversizedHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[(5 * 1024 * 1024) + 1])
        });
        using (var oversizedClient = new HttpClient(oversizedHandler))
        {
            const string oversizedUrl = "https://youtu.be/oversized";
            Assert.Null(await OnlineVideoThumbnailCache.GetOrDownloadAsync(
                oversizedUrl,
                "https://img.example.com/huge.jpg",
                oversizedClient));
            Assert.False(File.Exists(OnlineVideoThumbnailCache.GetCachePath(oversizedUrl)));
        }
    }

    [Fact]
    public async Task DeleteCachedThumbnail_RemovesExistingFileAndIgnoresMissingOrNull()
    {
        const string videoUrl = "https://youtu.be/delete-me";
        string cachePath = OnlineVideoThumbnailCache.GetCachePath(videoUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        await File.WriteAllBytesAsync(cachePath, [0xFF, 0xD8, 0xFF]);

        Assert.True(File.Exists(cachePath));

        OnlineVideoThumbnailCache.DeleteCachedThumbnail(videoUrl);
        Assert.False(File.Exists(cachePath));

        OnlineVideoThumbnailCache.DeleteCachedThumbnail(null);
        OnlineVideoThumbnailCache.DeleteCachedThumbnail("https://youtu.be/never-existed");
    }
}
