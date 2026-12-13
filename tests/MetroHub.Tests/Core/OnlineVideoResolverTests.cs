using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using Xunit;

namespace MetroHub.Tests;

public sealed class OnlineVideoResolverTests : IDisposable
{
    private readonly string _tempDir;

    public OnlineVideoResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MetroHub_OnlineVideoTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp directory cleanup errors
        }
    }

    [Theory]
    [InlineData("https://cdn.example.com/video.mp4", true)]
    [InlineData("http://cdn.example.com/stream.m3u8", true)]
    [InlineData("https://cdn.example.com/clip.webm?token=abc123", true)]
    [InlineData("https://cdn.example.com/movie.mkv#t=10", true)]
    [InlineData("https://cdn.example.com/LOOP.MOV", true)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", false)]
    [InlineData("https://vimeo.com/12345678", false)]
    [InlineData("ftp://cdn.example.com/video.mp4", false)]
    [InlineData(@"C:\Videos\loop.mp4", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsDirectMediaUrl_DetectsDirectHttpMediaStreams(string? url, bool expected)
    {
        Assert.Equal(expected, OnlineVideoResolver.IsDirectMediaUrl(url));
    }

    [Theory]
    [InlineData("https://cdn.example.com/loops/Sunset%20Waves.mp4?v=2", "Sunset Waves")]
    [InlineData("https://cdn.example.com/live/stream.m3u8", "stream")]
    [InlineData("https://cdn.example.com/.mp4", "cdn.example.com")]
    public void DeriveDirectTitle_ExtractsReadableTitle(string url, string expectedTitle)
    {
        Assert.Equal(expectedTitle, OnlineVideoResolver.DeriveDirectTitle(url));
    }

    [Theory]
    [InlineData(1080, "best[height<=1080][fps<=60][protocol^=m3u8]/bestvideo[height<=1080][fps<=60][ext=mp4]/best[height<=1080][fps<=60][ext=mp4]/bestvideo[height<=1080][fps<=60]/best[height<=1080]")]
    [InlineData(1440, "best[height<=1440][fps<=60][protocol^=m3u8]/bestvideo[height<=1440][fps<=60][ext=mp4]/best[height<=1440][fps<=60][ext=mp4]/bestvideo[height<=1440][fps<=60]/best[height<=1440]")]
    [InlineData(2160, "best[height<=2160][fps<=60][protocol^=m3u8]/bestvideo[height<=2160][fps<=60][ext=mp4]/best[height<=2160][fps<=60][ext=mp4]/bestvideo[height<=2160][fps<=60]/best[height<=2160]")]
    [InlineData(720, "best[height<=1080][fps<=60][protocol^=m3u8]/bestvideo[height<=1080][fps<=60][ext=mp4]/best[height<=1080][fps<=60][ext=mp4]/bestvideo[height<=1080][fps<=60]/best[height<=1080]")]
    [InlineData(0, "best[height<=1080][fps<=60][protocol^=m3u8]/bestvideo[height<=1080][fps<=60][ext=mp4]/best[height<=1080][fps<=60][ext=mp4]/bestvideo[height<=1080][fps<=60]/best[height<=1080]")]
    public void BuildFormatSelector_NormalizesHeightAndBuildsExpectedSelector(int height, string expectedSelector)
    {
        Assert.Equal(expectedSelector, OnlineVideoResolver.BuildFormatSelector(height));
    }

    [Fact]
    public void VerifySha256Sums_ValidatesMatchingAndRejectsMismatchOrMissingEntry()
    {
        string filePath = Path.Combine(_tempDir, "yt-dlp.exe");
        byte[] content = Encoding.UTF8.GetBytes("sample-yt-dlp-binary-payload");
        File.WriteAllBytes(filePath, content);
        string actualHex = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        string validSums = $"""
            0000000000000000000000000000000000000000000000000000000000000000  yt-dlp
            {actualHex}  yt-dlp.exe
            """;
        string binaryModeSums = $"{actualHex.ToUpperInvariant()} *yt-dlp.exe";
        string wrongHashSums = $"{new string('a', 64)}  yt-dlp.exe";
        string missingEntrySums = $"{actualHex}  yt-dlp_linux";

        Assert.True(OnlineVideoResolver.VerifySha256Sums(validSums, filePath));
        Assert.True(OnlineVideoResolver.VerifySha256Sums(binaryModeSums, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(wrongHashSums, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(missingEntrySums, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(string.Empty, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(validSums, Path.Combine(_tempDir, "missing.exe")));
    }

    [Fact]
    public void ParseYtDlpOutput_ParsesTitleAndStreamUrlCorrectly()
    {
        OnlineVideoResolution? normal = OnlineVideoResolver.ParseYtDlpOutput(
            "Lofi Beats\nhttps://stream.example.com/video.mp4\n",
            "youtube.com");
        Assert.NotNull(normal);
        Assert.Equal("https://stream.example.com/video.mp4", normal.StreamUrl);
        Assert.Equal("Lofi Beats", normal.Title);
        Assert.False(normal.IsDirect);

        OnlineVideoResolution? urlOnly = OnlineVideoResolver.ParseYtDlpOutput(
            "\r\nhttps://stream.example.com/live.m3u8\r\n",
            "example.com");
        Assert.NotNull(urlOnly);
        Assert.Equal("https://stream.example.com/live.m3u8", urlOnly.StreamUrl);
        Assert.Equal("example.com", urlOnly.Title);
        Assert.False(urlOnly.IsDirect);

        OnlineVideoResolution? multiUrl = OnlineVideoResolver.ParseYtDlpOutput(
            "Ambient Loop\nhttps://v.example.com/v.mp4\nhttps://a.example.com/a.m4a",
            "example.com");
        Assert.NotNull(multiUrl);
        Assert.Equal("https://v.example.com/v.mp4", multiUrl.StreamUrl);
        Assert.Equal("Ambient Loop", multiUrl.Title);

        Assert.Null(OnlineVideoResolver.ParseYtDlpOutput("ERROR: Video unavailable", "example.com"));
        Assert.Null(OnlineVideoResolver.ParseYtDlpOutput(string.Empty, "example.com"));
    }

    [Fact]
    public async Task ResolveAsync_DirectMediaUrl_BypassesHelperAndProcess()
    {
        var resolver = new OnlineVideoResolver(
            (_, _) => throw new InvalidOperationException("Process should not run for direct URLs"),
            (_, _) => throw new InvalidOperationException("Helper should not download for direct URLs"));

        OnlineVideoResolution result = await resolver.ResolveAsync("https://cdn.example.com/Neon%20City.mp4?v=1");

        Assert.Equal("https://cdn.example.com/Neon%20City.mp4?v=1", result.StreamUrl);
        Assert.Equal("Neon City", result.Title);
        Assert.True(result.IsDirect);
    }

    [Fact]
    public async Task ResolveAsync_CachesByNormalizedHeightAndInvalidateClearsEntries()
    {
        int run = 0;
        var statuses = new List<string>();
        var resolver = new OnlineVideoResolver(
            (_, _) =>
            {
                run++;
                return Task.FromResult((0, $"Title {run}\nhttps://stream.example.com/v{run}.mp4", string.Empty));
            },
            (_, _) => Task.CompletedTask);

        string targetUrl = "https://www.youtube.com/watch?v=abc123";
        string otherUrl = "https://www.youtube.com/watch?v=xyz789";

        OnlineVideoResolution first = await resolver.ResolveAsync(targetUrl, 1080, statuses.Add);
        OnlineVideoResolution secondSameNormalized = await resolver.ResolveAsync(targetUrl, 720, statuses.Add);
        OnlineVideoResolution other = await resolver.ResolveAsync(otherUrl, 1080, statuses.Add);

        Assert.Equal("Title 1", first.Title);
        Assert.Equal("https://stream.example.com/v1.mp4", first.StreamUrl);
        Assert.False(first.IsDirect);
        Assert.Equal(first, secondSameNormalized);
        Assert.Equal("Title 2", other.Title);
        Assert.Equal(["Loading...", "Loading..."], statuses);

        resolver.Invalidate(targetUrl);
        OnlineVideoResolution afterTargetedInvalidate = await resolver.ResolveAsync(targetUrl, 1080);
        OnlineVideoResolution otherStillCached = await resolver.ResolveAsync(otherUrl, 1080);

        Assert.Equal("Title 3", afterTargetedInvalidate.Title);
        Assert.Equal("https://stream.example.com/v3.mp4", afterTargetedInvalidate.StreamUrl);
        Assert.Equal("Title 2", otherStillCached.Title);

        resolver.Invalidate();
        OnlineVideoResolution afterClearAll = await resolver.ResolveAsync(otherUrl, 1080);
        Assert.Equal("Title 4", afterClearAll.Title);
    }

    [Fact]
    public void BackdropCatalog_OnlineVideoQualitiesAndModes_MatchExpectedValues()
    {
        Assert.Contains(BackdropCatalog.Modes, m => m.BackdropType == "OnlineVideo" && m.Label == "Online Video");

        Assert.Equal(3, BackdropCatalog.OnlineVideoQualities.Count);
        Assert.Equal(new OnlineVideoQualityOption(1080, "1080p 60fps (Default)"), BackdropCatalog.OnlineVideoQualities[0]);
        Assert.Equal(new OnlineVideoQualityOption(1440, "2K (1440p)"), BackdropCatalog.OnlineVideoQualities[1]);
        Assert.Equal(new OnlineVideoQualityOption(2160, "4K (2160p)"), BackdropCatalog.OnlineVideoQualities[2]);

        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(1080));
        Assert.Equal(1440, BackdropCatalog.NormalizeOnlineVideoHeight(1440));
        Assert.Equal(2160, BackdropCatalog.NormalizeOnlineVideoHeight(2160));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(720));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(0));
    }
}
