using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MetroHub.Core.Models;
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
    [InlineData(1080, true, "res:1080,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(1440, true, "res:1440,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(2160, true, "res:2160,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(720, true, "res:1080,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(0, true, "res:1080,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(1080, false, "res:1080,vcodec:h264,proto:m3u8,fps:60,ext:mp4")]
    [InlineData(2160, false, "res:2160,vcodec:h264,proto:m3u8,fps:60,ext:mp4")]
    public void BuildFormatSort_NormalizesHeightAndBuildsExpectedSortOrder(int height, bool canHwAv1, string expectedSort)
    {
        var caps = new HardwareVideoCapabilities(
            HwAv1: canHwAv1,
            MfAv1: canHwAv1,
            HwHevc: true,
            MfHevc: true,
            HwVp9: true);
        Assert.Equal(expectedSort, OnlineVideoResolver.BuildFormatSort(height, caps));
    }

    [Theory]
    [InlineData(false, false, false, false,
        "best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1]/bestvideo[vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1]/bestvideo[vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1]/best[vcodec!^=vp][vcodec!^=av01][vcodec!^=hev1][vcodec!^=hvc1]/best")]
    [InlineData(false, false, true, true,
        "best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01]/best[vcodec!^=vp][vcodec!^=av01]/best")]
    [InlineData(true, false, true, true,
        "best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01]/best[vcodec!^=vp][vcodec!^=av01]/best")]
    [InlineData(true, true, true, true,
        "best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp]/(bestvideo[protocol^=m3u8][vcodec!^=vp]/bestvideo[vcodec!^=vp])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp]/bestvideo[vcodec!^=vp]/best[vcodec!^=vp]/best")]
    public void BuildFormatSelector_ExcludesUnsupportedCodecsAndPrioritizesChunkedHls(
        bool hwAv1, bool mfAv1, bool hwHevc, bool mfHevc, string expectedSelector)
    {
        var caps = new HardwareVideoCapabilities(hwAv1, mfAv1, hwHevc, mfHevc, HwVp9: true);
        string actual = OnlineVideoResolver.BuildFormatSelector(caps);

        Assert.Equal(expectedSelector, actual);
        Assert.Contains("[vcodec!^=vp]", actual, StringComparison.Ordinal);
        Assert.True(
            actual.IndexOf("bestvideo[protocol^=m3u8]", StringComparison.Ordinal) <
            actual.IndexOf("bestvideo[vcodec", StringComparison.Ordinal));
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
        Assert.Equal("https://a.example.com/a.m4a", multiUrl.AudioStreamUrl);
        Assert.Equal("Ambient Loop", multiUrl.Title);

        OnlineVideoResolution? withMeta = OnlineVideoResolver.ParseYtDlpOutput(
            "Live Stream\nMETA:vcodec=avc1 acodec=mp4a 1920x1080@60 proto=m3u8_native ext=mp4 live=True\nhttps://stream.example.com/live.m3u8\n",
            "twitch.tv");
        Assert.NotNull(withMeta);
        Assert.Equal("Live Stream", withMeta.Title);
        Assert.Equal("https://stream.example.com/live.m3u8", withMeta.StreamUrl);
        Assert.Equal("vcodec=avc1 acodec=mp4a 1920x1080@60 proto=m3u8_native ext=mp4 live=True", withMeta.StreamMeta);
        Assert.True(withMeta.IsLive);

        Assert.Null(OnlineVideoResolver.ParseYtDlpOutput("ERROR: Video unavailable", "example.com"));
        Assert.Null(OnlineVideoResolver.ParseYtDlpOutput(string.Empty, "example.com"));
    }

    [Fact]
    public void ParseYtDlpOutput_ParsesTaggedSplitAndMuxedStreams()
    {
        OnlineVideoResolution? split = OnlineVideoResolver.ParseYtDlpOutput(
            "Split 4K\n" +
            "META:vcodec=vp9 acodec=mp4a.40.2 3840x2160@60 proto=https ext=webm live=False\n" +
            "REQ0:vp9|none|https://v.example.com/video.webm\n" +
            "REQ1:none|mp4a.40.2|https://a.example.com/audio.m4a\n" +
            "URL:NA\n",
            "youtube.com");

        Assert.NotNull(split);
        Assert.Equal("https://v.example.com/video.webm", split.StreamUrl);
        Assert.Equal("https://a.example.com/audio.m4a", split.AudioStreamUrl);
        Assert.Equal("Split 4K", split.Title);

        OnlineVideoResolution? swapped = OnlineVideoResolver.ParseYtDlpOutput(
            "Swapped Order\n" +
            "REQ0:none|mp4a.40.2|https://a.example.com/first-audio.m4a\n" +
            "REQ1:avc1.640028|none|https://v.example.com/second-video.mp4\n" +
            "URL:None\n",
            "youtube.com");

        Assert.NotNull(swapped);
        Assert.Equal("https://v.example.com/second-video.mp4", swapped.StreamUrl);
        Assert.Equal("https://a.example.com/first-audio.m4a", swapped.AudioStreamUrl);

        OnlineVideoResolution? muxed = OnlineVideoResolver.ParseYtDlpOutput(
            "Live Muxed\n" +
            "META:vcodec=avc1 acodec=mp4a 1920x1080@60 proto=m3u8_native ext=mp4 live=True\n" +
            "REQ0:NA|NA|NA\n" +
            "REQ1:NA|NA|NA\n" +
            "URL:https://stream.example.com/live.m3u8\n",
            "twitch.tv");

        Assert.NotNull(muxed);
        Assert.Equal("https://stream.example.com/live.m3u8", muxed.StreamUrl);
        Assert.Null(muxed.AudioStreamUrl);
        Assert.True(muxed.IsLive);

        OnlineVideoResolution? videoOnly = OnlineVideoResolver.ParseYtDlpOutput(
            "Silent Clip\n" +
            "REQ0:avc1.640028|none|https://v.example.com/silent.mp4\n" +
            "REQ1:NA|NA|NA\n" +
            "URL:NA\n",
            "example.com");

        Assert.NotNull(videoOnly);
        Assert.Equal("https://v.example.com/silent.mp4", videoOnly.StreamUrl);
        Assert.Null(videoOnly.AudioStreamUrl);

        Assert.Null(OnlineVideoResolver.ParseYtDlpOutput(
            "Audio Only\n" +
            "REQ0:none|mp4a.40.2|https://a.example.com/audio-only.m4a\n" +
            "REQ1:NA|NA|NA\n" +
            "URL:NA\n",
            "example.com"));
    }

    [Fact]
    public void ParseYtDlpOutput_ParsesThumbAndInfoAndNormalizesNaNone()
    {
        OnlineVideoResolution? rich = OnlineVideoResolver.ParseYtDlpOutput(
            "Tokyo Night — 雨 · Lo-Fi\n" +
            "META:vcodec=avc1 acodec=mp4a 1920x1080@60 proto=m3u8_native ext=mp4 live=False\n" +
            "THUMB:https://i.ytimg.com/vi/abc/hqdefault.jpg\n" +
            "INFO:03:45\tChannel 雨\ttrue\n" +
            "https://stream.example.com/rich.m3u8\n",
            "youtube.com");

        Assert.NotNull(rich);
        Assert.Equal("Tokyo Night — 雨 · Lo-Fi", rich.Title);
        Assert.Equal("https://stream.example.com/rich.m3u8", rich.StreamUrl);
        Assert.Equal("https://i.ytimg.com/vi/abc/hqdefault.jpg", rich.ThumbnailUrl);
        Assert.Equal("03:45", rich.Duration);
        Assert.Equal("Channel 雨", rich.Channel);
        Assert.True(rich.IsLive);

        OnlineVideoResolution? normalized = OnlineVideoResolver.ParseYtDlpOutput(
            "No Extras\n" +
            "META:vcodec=avc1 live=True\n" +
            "THUMB:NA\n" +
            "INFO:None\tNA\tFALSE\n" +
            "https://stream.example.com/plain.mp4\n",
            "example.com");

        Assert.NotNull(normalized);
        Assert.Null(normalized.ThumbnailUrl);
        Assert.Null(normalized.Duration);
        Assert.Null(normalized.Channel);
        Assert.False(normalized.IsLive);

        OnlineVideoResolution? emptyThumb = OnlineVideoResolver.ParseYtDlpOutput(
            "Empty Thumb\n" +
            "THUMB:\n" +
            "INFO:\tUploader\tNA\n" +
            "https://stream.example.com/vod.mp4\n",
            "example.com");

        Assert.NotNull(emptyThumb);
        Assert.Null(emptyThumb.ThumbnailUrl);
        Assert.Null(emptyThumb.Duration);
        Assert.Equal("Uploader", emptyThumb.Channel);
        Assert.False(emptyThumb.IsLive);
    }

    [Fact]
    public async Task ResolveAsync_ConfiguresUtf8ProcessEncodingAndPrintsThumbAndInfo()
    {
        ProcessStartInfo? capturedPsi = null;
        var resolver = new OnlineVideoResolver(
            (psi, _) =>
            {
                capturedPsi = psi;
                return Task.FromResult((
                    0,
                    "Café Del Mar — Chill\n" +
                    "META:vcodec=avc1 1920x1080@60 live=False\n" +
                    "THUMB:https://i.ytimg.com/vi/cafe/maxresdefault.jpg\n" +
                    "INFO:10:15\tChill Channel\tFalse\n" +
                    "https://stream.example.com/cafe.mp4\n",
                    string.Empty));
            },
            (_, _) => Task.CompletedTask);

        OnlineVideoResolution resolved = await resolver.ResolveAsync("https://www.youtube.com/watch?v=cafedelmar");

        Assert.NotNull(capturedPsi);
        Assert.Equal(Encoding.UTF8, capturedPsi.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8, capturedPsi.StandardErrorEncoding);

        int encodingIdx = capturedPsi.ArgumentList.IndexOf("--encoding");
        Assert.True(encodingIdx >= 0 && encodingIdx + 1 < capturedPsi.ArgumentList.Count);
        Assert.Equal("utf-8", capturedPsi.ArgumentList[encodingIdx + 1]);
        Assert.Contains("--no-playlist", capturedPsi.ArgumentList);
        Assert.DoesNotContain("--get-url", capturedPsi.ArgumentList);
        Assert.Contains("THUMB:%(thumbnail)s", capturedPsi.ArgumentList);
        Assert.Contains("INFO:%(duration_string)s\t%(channel,uploader)s\t%(is_live)s", capturedPsi.ArgumentList);
        Assert.Contains("REQ0:%(requested_formats.0.vcodec)s|%(requested_formats.0.acodec)s|%(requested_formats.0.url)s", capturedPsi.ArgumentList);
        Assert.Contains("REQ1:%(requested_formats.1.vcodec)s|%(requested_formats.1.acodec)s|%(requested_formats.1.url)s", capturedPsi.ArgumentList);
        Assert.Contains("URL:%(url)s", capturedPsi.ArgumentList);

        Assert.Equal("Café Del Mar — Chill", resolved.Title);
        Assert.Equal("https://i.ytimg.com/vi/cafe/maxresdefault.jpg", resolved.ThumbnailUrl);
        Assert.Equal("10:15", resolved.Duration);
        Assert.Equal("Chill Channel", resolved.Channel);
        Assert.False(resolved.IsLive);
    }

    [Fact]
    public void BackdropManager_SyncOnlineVideoHistoryEntry_PopulatesPreservesAndInsertsMetadata()
    {
        var settings = new AppSettings
        {
            OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://youtu.be/legacy", "Old Title")
            ]
        };

        var fullResolved = new OnlineVideoResolution(
            "https://stream.example.com/1.m3u8",
            "Updated Title",
            IsDirect: false,
            ThumbnailUrl: "https://i.ytimg.com/vi/1/hq.jpg",
            Duration: "04:20",
            Channel: "Creator",
            IsLive: true);

        BackdropManager.SyncOnlineVideoHistoryEntry(settings, "HTTPS://YOUTU.BE/LEGACY", fullResolved);

        OnlineVideoHistoryItem populated = Assert.Single(settings.OnlineVideoHistory);
        Assert.Equal("Updated Title", populated.Title);
        Assert.Equal("https://i.ytimg.com/vi/1/hq.jpg", populated.ThumbnailUrl);
        Assert.Equal("04:20", populated.Duration);
        Assert.Equal("Creator", populated.Channel);
        Assert.True(populated.IsLive);

        // Partial resolution omits metadata: existing values must be preserved.
        var partialResolved = new OnlineVideoResolution(
            "https://stream.example.com/1.mp4",
            "Updated Title",
            IsDirect: true);

        BackdropManager.SyncOnlineVideoHistoryEntry(settings, "https://youtu.be/legacy", partialResolved);

        OnlineVideoHistoryItem preserved = Assert.Single(settings.OnlineVideoHistory);
        Assert.Equal("https://i.ytimg.com/vi/1/hq.jpg", preserved.ThumbnailUrl);
        Assert.Equal("04:20", preserved.Duration);
        Assert.Equal("Creator", preserved.Channel);
        Assert.True(preserved.IsLive);

        // New URL inserts at index 0 with full metadata.
        var newResolved = new OnlineVideoResolution(
            "https://stream.example.com/2.mp4",
            "Second Video",
            IsDirect: false,
            ThumbnailUrl: "https://i.ytimg.com/vi/2/hq.jpg",
            Duration: "01:05",
            Channel: "Second Channel",
            IsLive: false);

        BackdropManager.SyncOnlineVideoHistoryEntry(settings, " https://youtu.be/new ", newResolved);

        Assert.Equal(2, settings.OnlineVideoHistory.Count);
        Assert.Equal("https://youtu.be/new", settings.OnlineVideoHistory[0].Url);
        Assert.Equal("Second Video", settings.OnlineVideoHistory[0].Title);
        Assert.Equal("https://i.ytimg.com/vi/2/hq.jpg", settings.OnlineVideoHistory[0].ThumbnailUrl);
        Assert.Equal("01:05", settings.OnlineVideoHistory[0].Duration);
        Assert.Equal("Second Channel", settings.OnlineVideoHistory[0].Channel);
        Assert.False(settings.OnlineVideoHistory[0].IsLive);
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
        Assert.Equal(new OnlineVideoQualityOption(1080, "1080p"), BackdropCatalog.OnlineVideoQualities[0]);
        Assert.Equal(new OnlineVideoQualityOption(1440, "1440p"), BackdropCatalog.OnlineVideoQualities[1]);
        Assert.Equal(new OnlineVideoQualityOption(2160, "4K"), BackdropCatalog.OnlineVideoQualities[2]);

        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(1080));
        Assert.Equal(1440, BackdropCatalog.NormalizeOnlineVideoHeight(1440));
        Assert.Equal(2160, BackdropCatalog.NormalizeOnlineVideoHeight(2160));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(720));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(0));
    }

    [Theory]
    [InlineData("vcodec=avc1.64002A acodec=mp4a 1920x1080@60 proto=m3u8_native", 1080)]
    [InlineData("vcodec=h26x acodec=none 1280x720@30", 720)]
    [InlineData("vcodec=hev1 3840x2160", 2160)]
    [InlineData(null, null)]
    [InlineData("vcodec=avc1 proto=m3u8", null)]
    public void TryParseResolvedHeight_ExtractsVideoHeightSafely(string? streamMeta, int? expected)
    {
        Assert.Equal(expected, OnlineVideoResolver.TryParseResolvedHeight(streamMeta));
    }

    [Theory]
    [InlineData(2160, "vcodec=avc1 1920x1080@60", false, "Playing 1080p (highest GPU-supported stream)")]
    [InlineData(2160, "vcodec=av01 1920x1080@60", true, "Playing 1080p (highest available)")]
    [InlineData(2160, "vcodec=avc1 1280x720@30", false, "Playing 720p (highest available)")]
    [InlineData(2160, "vcodec=hev1 3840x2160@60", false, "")]
    [InlineData(1080, "vcodec=avc1 1920x1080@60", false, "")]
    [InlineData(2160, null, false, "")]
    public void FormatResolutionNotice_ReportsOnlyActualDowngrades(
        int requestedMaxHeight,
        string? streamMeta,
        bool canHwAv1,
        string expectedNotice)
    {
        var caps = new HardwareVideoCapabilities(canHwAv1, canHwAv1, true, true, true);
        var resolved = new OnlineVideoResolution("https://stream.example.com/v.m3u8", "Video", IsDirect: false, streamMeta);
        Assert.Equal(expectedNotice, OnlineVideoResolver.FormatResolutionNotice(requestedMaxHeight, resolved, caps));
    }

    [Theory]
    [InlineData(1080, false, "res:1080,vcodec:h264,proto:m3u8,fps:60,ext:mp4")]
    [InlineData(1440, false, "res:1440,hdr:sdr,fps:60")]
    [InlineData(2160, false, "res:2160,hdr:sdr,fps:60")]
    [InlineData(1080, true, "res:1080,fps:60,proto:m3u8,ext:mp4")]
    [InlineData(2160, true, "res:2160,hdr:sdr,fps:60")]
    public void BuildFormatSort_WithWebmVp9Ready_SwitchesToSdrResolutionSortAbove1080p(
        int height,
        bool canHwAv1,
        string expectedSort)
    {
        var caps = new HardwareVideoCapabilities(
            HwAv1: canHwAv1,
            MfAv1: canHwAv1,
            HwHevc: true,
            MfHevc: true,
            HwVp9: true,
            MfVp9: true,
            WebmHandlerReady: true);
        Assert.Equal(expectedSort, OnlineVideoResolver.BuildFormatSort(height, caps));
    }

    [Theory]
    [InlineData(1080, false,
        "best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01]/best[vcodec!^=vp][vcodec!^=av01]/best")]
    [InlineData(1440, false,
        "best[protocol^=m3u8][acodec!=none][height>1080][height<=1440][vcodec!^=vp][vcodec!^=av01]/(bestvideo[height>1080][height<=1440][protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[height>1080][height<=1440][ext=webm][vcodec^=vp])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01]/best[vcodec!^=vp][vcodec!^=av01]/best")]
    [InlineData(2160, false,
        "best[protocol^=m3u8][acodec!=none][height>1080][height<=2160][vcodec!^=vp][vcodec!^=av01]/(bestvideo[height>1080][height<=2160][protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[height>1080][height<=2160][ext=webm][vcodec^=vp])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp][vcodec!^=av01]/(bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp][vcodec!^=av01]/bestvideo[vcodec!^=vp][vcodec!^=av01]/best[vcodec!^=vp][vcodec!^=av01]/best")]
    [InlineData(2160, true,
        "best[protocol^=m3u8][acodec!=none][height>1080][height<=2160][vcodec!^=vp]/(bestvideo[height>1080][height<=2160][protocol^=m3u8][vcodec!^=vp]/bestvideo[height>1080][height<=2160][ext=mp4][vcodec^=av01]/bestvideo[height>1080][height<=2160][ext=webm][vcodec^=vp])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/best[protocol^=m3u8][acodec!=none][height>=720][vcodec!^=vp]/(bestvideo[protocol^=m3u8][vcodec!^=vp]/bestvideo[vcodec!^=vp])+(bestaudio[ext=m4a]/bestaudio[protocol^=m3u8]/bestaudio)/bestvideo[protocol^=m3u8][vcodec!^=vp]/bestvideo[vcodec!^=vp]/best[vcodec!^=vp]/best")]
    public void BuildFormatSelector_WithWebmVp9Ready_AllowsWebmVp9Above1080pAndKeepsHlsFallback(
        int maxHeight,
        bool canHwAv1,
        string expectedSelector)
    {
        var caps = new HardwareVideoCapabilities(
            HwAv1: canHwAv1,
            MfAv1: canHwAv1,
            HwHevc: true,
            MfHevc: true,
            HwVp9: true,
            MfVp9: true,
            WebmHandlerReady: true);
        Assert.Equal(expectedSelector, OnlineVideoResolver.BuildFormatSelector(caps, maxHeight));
    }

    [Fact]
    public void HardwareVideoCapabilities_DoNotUseHelpers_DetectAndRemoveClsidCleanly()
    {
        string testSubKey = $@"Software\MetroHub_OnlineVideoTest_{Guid.NewGuid():N}";
        const string clsid = "{1f9a2c18-d89e-463e-b4f4-bb90152acc64}";

        try
        {
            Assert.False(HardwareVideoCapabilities.IsClsidBlockedInDoNotUse(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));
            Assert.False(HardwareVideoCapabilities.HasByteStreamHandlerInRegistry(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));

            using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testSubKey))
            {
                key.SetValue(clsid.ToUpperInvariant(), string.Empty);
            }

            Assert.True(HardwareVideoCapabilities.IsClsidBlockedInDoNotUse(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));
            Assert.True(HardwareVideoCapabilities.HasByteStreamHandlerInRegistry(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));
            Assert.True(HardwareVideoCapabilities.TryRemoveClsidFromDoNotUse(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));
            Assert.False(HardwareVideoCapabilities.IsClsidBlockedInDoNotUse(Microsoft.Win32.Registry.CurrentUser, testSubKey, clsid));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData("https://rr1---sn.googlevideo.com/videoplayback?itag=315&id=1", "mms://rr1---sn.googlevideo.com:443/videoplayback?itag=315&id=1")]
    [InlineData("http://cdn.example.com/clip.webm?v=2", "mms://cdn.example.com:80/clip.webm?v=2")]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_playlist/index.m3u8", null)]
    [InlineData(@"C:\Videos\loop.mp4", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TryBuildWinInetMmsUrl_NormalizesProgressiveHttpUrlsAndSkipsOthers(string? input, string? expected)
    {
        Assert.Equal(expected, CompositionVideoBackdropHost.TryBuildWinInetMmsUrl(input));
    }

    [Theory]
    [InlineData("mms://rr1---sn-cvh.googlevideo.com:443/videoplayback?itag=315&id=1", true)]
    [InlineData("https://rr1---sn-cvh.googlevideo.com/videoplayback?itag=140&id=1", true)]
    [InlineData("https://example.com/assets/app.js", false)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_playlist/index.m3u8", false)]
    [InlineData(null, false)]
    public void WinInetVideoCacheCleaner_IsStreamingVideoCacheUrl_IdentifiesOnlyStreamingVideoEntries(string? url, bool expected)
    {
        Assert.Equal(expected, MetroHub.Presentation.Controllers.WinInetVideoCacheCleaner.IsStreamingVideoCacheUrl(url));
    }

    [Fact]
    public void WinInetVideoCacheCleaner_AreSameStreamingVideo_MatchesRedirectsWithoutCollidingAudioAndVideo()
    {
        string videoHttps = "https://rr2---sn-a.googlevideo.com/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&ip=1.2.3.4";
        string videoMmsSameHost = "mms://rr2---sn-a.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&ip=1.2.3.4";
        string videoMmsRedirected = "mms://rr1---sn-b.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&lmt=99";
        string audioMmsSameVideo = "mms://rr1---sn-b.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=140&ip=1.2.3.4";

        Assert.True(MetroHub.Presentation.Controllers.WinInetVideoCacheCleaner.AreSameStreamingVideo(videoMmsSameHost, videoHttps));
        Assert.True(MetroHub.Presentation.Controllers.WinInetVideoCacheCleaner.AreSameStreamingVideo(videoMmsRedirected, videoHttps));
        Assert.False(MetroHub.Presentation.Controllers.WinInetVideoCacheCleaner.AreSameStreamingVideo(audioMmsSameVideo, videoHttps));
    }

    [Fact]
    public void WinInetVideoCacheCleaner_DeleteOrphanedVideoFiles_RemovesOnlyStaleUnreferencedVideoplaybackFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"metrohub_inet_orphan_{Guid.NewGuid():N}");
        string subA = Path.Combine(root, "Z7V3L075");
        string subB = Path.Combine(root, "0IP2Y30X");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        try
        {
            DateTime cutoff = new(2026, 12, 16, 5, 0, 0, DateTimeKind.Utc);
            string staleOrphan = Path.Combine(subA, "videoplayback[5].dat");
            string activeReferenced = Path.Combine(subA, "videoplayback[6].dat");
            string newerOrphan = Path.Combine(subB, "videoplayback[8].dat");
            string systemIndex = Path.Combine(subB, "index[9].dat");
            string containerDat = Path.Combine(root, "container.dat");

            File.WriteAllBytes(staleOrphan, new byte[1024]);
            File.WriteAllBytes(activeReferenced, new byte[2048]);
            File.WriteAllBytes(newerOrphan, new byte[512]);
            File.WriteAllBytes(systemIndex, new byte[256]);
            File.WriteAllBytes(containerDat, new byte[256]);

            File.SetLastWriteTimeUtc(staleOrphan, cutoff.AddMinutes(-10));
            File.SetLastWriteTimeUtc(activeReferenced, cutoff.AddMinutes(-10));
            File.SetLastWriteTimeUtc(newerOrphan, cutoff.AddMinutes(1));
            File.SetLastWriteTimeUtc(systemIndex, cutoff.AddMinutes(-10));
            File.SetLastWriteTimeUtc(containerDat, cutoff.AddMinutes(-10));

            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetFullPath(activeReferenced)
            };

            (int count, long bytes) = MetroHub.Presentation.Controllers.WinInetVideoCacheCleaner.DeleteOrphanedVideoFiles(
                root,
                referenced,
                cutoff);

            Assert.Equal(1, count);
            Assert.Equal(1024L, bytes);
            Assert.False(File.Exists(staleOrphan));
            Assert.True(File.Exists(activeReferenced));
            Assert.True(File.Exists(newerOrphan));
            Assert.True(File.Exists(systemIndex));
            Assert.True(File.Exists(containerDat));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
