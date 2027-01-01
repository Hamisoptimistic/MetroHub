using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using Xunit;

using MetroHub.Core.Media;
using MetroHub.Presentation.Media;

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

    [Fact]
    public void ParseYtDlpJson_ExtractsMetadataFormatsDurationAndTopLevelFallback()
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);

        string vodJson = """
            {
              "title": "Tokyo Night — 雨 · Lo-Fi",
              "thumbnail": "https://i.ytimg.com/vi/abc/hqdefault.jpg",
              "duration": 225.4,
              "uploader": "Channel 雨",
              "is_live": false,
              "formats": [
                { "url": "https://v.example.com/360.mp4", "vcodec": "avc1.42001E", "acodec": "mp4a.40.2", "width": 640, "height": 360, "fps": 30, "protocol": "https", "ext": "mp4", "tbr": 500 },
                { "url": "https://v.example.com/720.mp4", "vcodec": "avc1.4d401f", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "protocol": "https", "ext": "mp4", "tbr": 2200 },
                { "url": "https://v.example.com/1080_30.mp4", "vcodec": "avc1.640028", "acodec": "none", "width": 1920, "height": 1080, "fps": 30, "protocol": "https", "ext": "mp4", "tbr": 4500 },
                { "url": "https://v.example.com/1080_60_webm.webm", "vcodec": "vp9", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "webm", "tbr": 4200 },
                { "url": "https://v.example.com/1080_60.mp4", "vcodec": "avc1.64002a", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4", "tbr": 4000 },
                { "url": "https://v.example.com/1440_60.webm", "vcodec": "vp9", "acodec": "none", "width": 2560, "height": 1440, "fps": 60, "protocol": "https", "ext": "webm", "tbr": 9000 },
                { "url": "https://v.example.com/2160_60.webm", "vcodec": "vp9", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "protocol": "https", "ext": "webm", "tbr": 18000 },
                { "url": "https://a.example.com/audio.webm", "vcodec": "none", "acodec": "opus", "ext": "webm", "protocol": "https", "abr": 160 },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
              ]
            }
            """;

        OnlineVideoResolution? resolved1080 = OnlineVideoResolver.ParseYtDlpJson(vodJson, "youtube.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved1080);
        Assert.Equal("Tokyo Night — 雨 · Lo-Fi", resolved1080.Title);
        Assert.Equal("https://v.example.com/1080_60.mp4", resolved1080.StreamUrl);
        Assert.Equal("https://a.example.com/audio.m4a", resolved1080.AudioStreamUrl);
        Assert.Equal("https://i.ytimg.com/vi/abc/hqdefault.jpg", resolved1080.ThumbnailUrl);
        Assert.Equal("3:45", resolved1080.Duration);
        Assert.Equal("Channel 雨", resolved1080.Channel);
        Assert.False(resolved1080.IsLive);
        Assert.False(resolved1080.IsDirect);
        Assert.Equal(1080, OnlineVideoResolver.TryParseResolvedHeight(resolved1080.StreamMeta));

        Assert.NotNull(resolved1080.Qualities);
        Assert.Equal(4, resolved1080.Qualities.Count);
        Assert.Equal(2160, resolved1080.Qualities[0].Height);
        Assert.Equal("4K", resolved1080.Qualities[0].Label);
        Assert.True(resolved1080.Qualities[0].UsesSplitAudio);
        Assert.Equal(1440, resolved1080.Qualities[1].Height);
        Assert.Equal("2K", resolved1080.Qualities[1].Label);
        Assert.Equal(1080, resolved1080.Qualities[2].Height);
        Assert.Equal("1080p", resolved1080.Qualities[2].Label);
        Assert.Equal(720, resolved1080.Qualities[3].Height);
        Assert.Equal("720p", resolved1080.Qualities[3].Label);

        // Top-level live fallback when formats array is absent
        string topLevelLiveJson = """
            {
              "title": "NA",
              "duration_string": "None",
              "channel": "Live Channel",
              "is_live": true,
              "url": "https://stream.example.com/live.m3u8",
              "vcodec": "avc1.64002a",
              "acodec": "mp4a.40.2",
              "width": 1920,
              "height": 1080,
              "fps": 60,
              "protocol": "m3u8_native",
              "ext": "mp4"
            }
            """;

        OnlineVideoResolution? live = OnlineVideoResolver.ParseYtDlpJson(topLevelLiveJson, "twitch.tv", maxHeight: 1080, caps);
        Assert.NotNull(live);
        Assert.Equal("twitch.tv", live.Title);
        Assert.Equal("https://stream.example.com/live.m3u8", live.StreamUrl);
        Assert.Null(live.AudioStreamUrl);
        Assert.Null(live.Duration);
        Assert.Equal("Live Channel", live.Channel);
        Assert.True(live.IsLive);
        Assert.Single(live.Qualities!);
        Assert.False(live.Qualities![0].UsesSplitAudio);

        Assert.Null(OnlineVideoResolver.ParseYtDlpJson("not json", "example.com", 1080, caps));
        Assert.Null(OnlineVideoResolver.ParseYtDlpJson(string.Empty, "example.com", 1080, caps));
    }

    [Fact]
    public void ParseYtDlpJson_RejectsJunkFormatsAndEnforcesSdrAndHardwareFilters()
    {
        var allCaps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);

        string json = """
            {
              "title": "Filter Test",
              "formats": [
                { "url": "rtmp://bad.example.com/stream", "vcodec": "avc1", "acodec": "none", "height": 1080, "fps": 60, "protocol": "rtmp", "ext": "mp4" },
                { "url": "https://drm.example.com/v.mp4", "vcodec": "avc1", "acodec": "none", "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4", "has_drm": true },
                { "url": "https://sb.example.com/sb.mhtml", "vcodec": "images", "acodec": "none", "height": 1080, "protocol": "https", "ext": "mhtml" },
                { "url": "https://dash.example.com/manifest.mpd", "vcodec": "avc1", "acodec": "none", "height": 1080, "fps": 60, "protocol": "http_dash_segments", "ext": "mp4" },
                { "url": "https://hdr.example.com/2160_hdr.webm", "vcodec": "vp09.02.10.10", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "dynamic_range": "HDR10", "protocol": "https", "ext": "webm", "tbr": 25000 },
                { "url": "https://av1.example.com/1440_av1.mp4", "vcodec": "av01.0.08M.08", "acodec": "none", "width": 2560, "height": 1440, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "mp4", "tbr": 8000 },
                { "url": "https://hevc.example.com/1080_hevc.mp4", "vcodec": "hev1.1.6.L120.90", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "mp4", "tbr": 5000 },
                { "url": "https://hevc-tag.example.com/1080_hevc_tag.mp4", "vcodec": "hevc", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "mp4", "tbr": 4800 },
                { "url": "https://vp9.example.com/1080_vp9.webm", "vcodec": "vp9", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "webm", "tbr": 4500 },
                { "url": "https://h264.example.com/720_h264.mp4", "vcodec": "avc1.4d401f", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "mp4", "tbr": 2500 },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
              ]
            }
            """;

        // With full HW support: HDR 2160p is excluded because SDR exists; 1440p AV1, 1080p HEVC, 720p H264 remain
        OnlineVideoResolution? full = OnlineVideoResolver.ParseYtDlpJson(json, "example.com", maxHeight: 2160, allCaps);
        Assert.NotNull(full);
        Assert.Equal("https://av1.example.com/1440_av1.mp4", full.StreamUrl);
        Assert.Equal([1440, 1080, 720], [full.Qualities![0].Height, full.Qualities[1].Height, full.Qualities[2].Height]);

        // With no AV1/HEVC/WebM-VP9 support: only 720p H264 survives
        var h264OnlyCaps = new HardwareVideoCapabilities(false, false, false, false, false, false, false);
        OnlineVideoResolution? h264Only = OnlineVideoResolver.ParseYtDlpJson(json, "example.com", maxHeight: 2160, h264OnlyCaps);
        Assert.NotNull(h264Only);
        Assert.Equal("https://h264.example.com/720_h264.mp4", h264Only.StreamUrl);
        Assert.Single(h264Only.Qualities!);

        // If zero SDR formats exist, HDR-only video still plays
        string hdrOnlyJson = """
            {
              "title": "HDR Only",
              "formats": [
                { "url": "https://hdr.example.com/2160_hdr.webm", "vcodec": "vp09.02.10.10", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "dynamic_range": "HDR10", "protocol": "https", "ext": "webm" }
              ]
            }
            """;
        OnlineVideoResolution? hdrFallback = OnlineVideoResolver.ParseYtDlpJson(hdrOnlyJson, "example.com", maxHeight: 2160, allCaps);
        Assert.NotNull(hdrFallback);
        Assert.Equal("https://hdr.example.com/2160_hdr.webm", hdrFallback.StreamUrl);

        // Real YouTube VOD layout: m3u8_native fMP4 carrying vp09 must never be chosen over avc1 HLS (<=1080p) or https WebM VP9 (>1080p)
        string hlsVp9TrapJson = """
            {
              "title": "Bergen Norway",
              "is_live": false,
              "formats": [
                { "url": "https://hls.example.com/720_avc.m3u8", "vcodec": "avc1.640020", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 4296 },
                { "url": "https://hls.example.com/720_vp9.m3u8", "vcodec": "vp09.00.40.08", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 11516 },
                { "url": "https://hls.example.com/1080_avc.m3u8", "vcodec": "avc1.64002A", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 6182 },
                { "url": "https://hls.example.com/1080_vp9.m3u8", "vcodec": "vp09.00.41.08", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 18734 },
                { "url": "https://v.example.com/1440.webm", "vcodec": "vp9", "acodec": "none", "width": 2560, "height": 1440, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "webm", "tbr": 10254 },
                { "url": "https://hls.example.com/1440_vp9.m3u8", "vcodec": "vp09.00.50.08", "acodec": "none", "width": 2560, "height": 1440, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 50240 },
                { "url": "https://v.example.com/2160.webm", "vcodec": "vp9", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "dynamic_range": "SDR", "protocol": "https", "ext": "webm", "tbr": 18571 },
                { "url": "https://hls.example.com/2160_vp9.m3u8", "vcodec": "vp09.00.51.08", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "dynamic_range": "SDR", "protocol": "m3u8_native", "ext": "mp4", "tbr": 70722 },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
              ]
            }
            """;
        var vp9NoAv1Caps = new HardwareVideoCapabilities(false, true, true, true, true, true, true);
        OnlineVideoResolution? yt4k = OnlineVideoResolver.ParseYtDlpJson(hlsVp9TrapJson, "youtube.com", maxHeight: 2160, vp9NoAv1Caps);
        Assert.NotNull(yt4k);
        Assert.Equal("https://v.example.com/2160.webm", yt4k.StreamUrl);
        Assert.Equal(4, yt4k.Qualities!.Count);
        Assert.Equal("https://v.example.com/2160.webm", yt4k.Qualities[0].StreamUrl);
        Assert.Equal("https://v.example.com/1440.webm", yt4k.Qualities[1].StreamUrl);
        Assert.Equal("https://hls.example.com/1080_avc.m3u8", yt4k.Qualities[2].StreamUrl);
        Assert.Equal("https://hls.example.com/720_avc.m3u8", yt4k.Qualities[3].StreamUrl);
    }

    [Fact]
    public void ParseYtDlpJson_VodAvoidsMuxedSplitFlip_LivePrefersMuxedHls_AndLowResFallsBack()
    {
        var caps = new HardwareVideoCapabilities(false, false, true, true, true, true, true);

        // VOD: even when 720p has a muxed MP4, split video-only stays selected across all tiers so switching never flips muxed <-> split
        string vodMixedJson = """
            {
              "title": "VOD Consistency",
              "is_live": false,
              "formats": [
                { "url": "https://v.example.com/720_muxed.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 1280, "height": 720, "fps": 60, "protocol": "https", "ext": "mp4", "tbr": 3000 },
                { "url": "https://v.example.com/720_split.mp4", "vcodec": "avc1", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "protocol": "https", "ext": "mp4", "tbr": 2200 },
                { "url": "https://v.example.com/1440_split.webm", "vcodec": "vp9", "acodec": "none", "width": 2560, "height": 1440, "fps": 60, "protocol": "https", "ext": "webm", "tbr": 9000 },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
              ]
            }
            """;
        OnlineVideoResolution? vod = OnlineVideoResolver.ParseYtDlpJson(vodMixedJson, "youtube.com", maxHeight: 720, caps);
        Assert.NotNull(vod);
        Assert.Equal("https://v.example.com/720_split.mp4", vod.StreamUrl);
        Assert.Equal("https://a.example.com/audio.m4a", vod.AudioStreamUrl);
        Assert.All(vod.Qualities!, q => Assert.True(q.UsesSplitAudio));

        // Live: prefers muxed HLS with UsesSplitAudio = false and AudioStreamUrl = null
        string liveJson = """
            {
              "title": "Live Stream",
              "is_live": true,
              "formats": [
                { "url": "https://v.example.com/1080_split.mp4", "vcodec": "avc1", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" },
                { "url": "https://v.example.com/1080_live.m3u8", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 60, "protocol": "m3u8_native", "ext": "mp4" },
                { "url": "https://v.example.com/720_live.m3u8", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 1280, "height": 720, "fps": 60, "protocol": "m3u8_native", "ext": "mp4" },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "m3u8_native", "abr": 128 }
              ]
            }
            """;
        OnlineVideoResolution? live = OnlineVideoResolver.ParseYtDlpJson(liveJson, "twitch.tv", maxHeight: 1080, caps);
        Assert.NotNull(live);
        Assert.Equal("https://v.example.com/1080_live.m3u8", live.StreamUrl);
        Assert.Null(live.AudioStreamUrl);
        Assert.All(live.Qualities!, q => Assert.False(q.UsesSplitAudio));

        // Low-res-only video (<720p) still resolves to best available tier
        string lowResJson = """
            {
              "title": "Old Clip",
              "formats": [
                { "url": "https://v.example.com/360.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 640, "height": 360, "fps": 30, "protocol": "https", "ext": "mp4" },
                { "url": "https://v.example.com/480.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 854, "height": 480, "fps": 30, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;
        OnlineVideoResolution? lowRes = OnlineVideoResolver.ParseYtDlpJson(lowResJson, "example.com", maxHeight: 1080, caps);
        Assert.NotNull(lowRes);
        Assert.Equal("https://v.example.com/480.mp4", lowRes.StreamUrl);
        Assert.Null(lowRes.AudioStreamUrl);
        Assert.Single(lowRes.Qualities!);
        Assert.Equal(480, lowRes.Qualities![0].Height);

        // When all tiers exceed requested maxHeight, falls back to lowest available tier; also 60fps beats 120fps and VOD muxed-only uses null audio
        string highOnlyJson = """
            {
              "title": "HiRes Muxed",
              "formats": [
                { "url": "https://v.example.com/1080_120.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 120, "protocol": "https", "ext": "mp4" },
                { "url": "https://v.example.com/1080_60.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" },
                { "url": "https://v.example.com/1440_60.mp4", "vcodec": "avc1", "acodec": "mp4a.40.2", "width": 2560, "height": 1440, "fps": 60, "protocol": "https", "ext": "mp4" },
                { "url": "https://a.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
              ]
            }
            """;
        OnlineVideoResolution? highOnly = OnlineVideoResolver.ParseYtDlpJson(highOnlyJson, "example.com", maxHeight: 720, caps);
        Assert.NotNull(highOnly);
        Assert.Equal("https://v.example.com/1080_60.mp4", highOnly.StreamUrl);
        Assert.Null(highOnly.AudioStreamUrl);
        Assert.All(highOnly.Qualities!, q => Assert.False(q.UsesSplitAudio));
    }

    [Fact]
    public async Task ResolveAsync_ConfiguresUtf8AndDumpSingleJson()
    {
        ProcessStartInfo? capturedPsi = null;
        const string jsonPayload = """
            {
              "title": "Café Del Mar — Chill",
              "thumbnail": "https://i.ytimg.com/vi/cafe/maxresdefault.jpg",
              "duration_string": "10:15",
              "channel": "Chill Channel",
              "is_live": false,
              "formats": [
                { "url": "https://stream.example.com/cafe.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        var resolver = new OnlineVideoResolver(
            (psi, _) =>
            {
                capturedPsi = psi;
                return Task.FromResult((0, jsonPayload, string.Empty));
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
        Assert.Contains("--no-warnings", capturedPsi.ArgumentList);
        Assert.Contains("--ignore-config", capturedPsi.ArgumentList);
        Assert.Contains("--dump-single-json", capturedPsi.ArgumentList);
        Assert.DoesNotContain("--print", capturedPsi.ArgumentList);
        Assert.DoesNotContain("-S", capturedPsi.ArgumentList);
        Assert.DoesNotContain("-f", capturedPsi.ArgumentList);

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

        OnlineMediaEngine.SyncOnlineVideoHistoryEntry(settings, "HTTPS://YOUTU.BE/LEGACY", fullResolved);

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

        OnlineMediaEngine.SyncOnlineVideoHistoryEntry(settings, "https://youtu.be/legacy", partialResolved);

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

        OnlineMediaEngine.SyncOnlineVideoHistoryEntry(settings, " https://youtu.be/new ", newResolved);

        Assert.Equal(2, settings.OnlineVideoHistory.Count);
        Assert.Equal("https://youtu.be/new", settings.OnlineVideoHistory[0].Url);
        Assert.Equal("Second Video", settings.OnlineVideoHistory[0].Title);
        Assert.Equal("https://i.ytimg.com/vi/2/hq.jpg", settings.OnlineVideoHistory[0].ThumbnailUrl);
        Assert.Equal("01:05", settings.OnlineVideoHistory[0].Duration);
        Assert.Equal("Second Channel", settings.OnlineVideoHistory[0].Channel);
        Assert.False(settings.OnlineVideoHistory[0].IsLive);
    }

    [Fact]
    public void SyncOnlineVideoHistoryEntry_RestoresDirectAudioMetadataWithoutOverwritingNonDirect()
    {
        var settings = new AppSettings
        {
            OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem(
                    "https://cdn.example.com/audio/ep42.mp3?token=1",
                    "Ep 42 - Deep Dive",
                    "https://is5-ssl.mzstatic.com/art/600x600bb.jpg",
                    "42:10",
                    "Tech Talk Show",
                    IsAudioOnly: true)
            ]
        };

        var directResolved = new OnlineVideoResolution(
            "https://cdn.example.com/audio/ep42.mp3?token=1",
            "ep42.mp3",
            IsDirect: true,
            FileExtension: "mp3",
            AudioCodec: "mp3",
            IsAudioOnly: true);

        OnlineVideoResolution enriched = OnlineMediaEngine.SyncOnlineVideoHistoryEntry(
            settings,
            "https://cdn.example.com/audio/ep42.mp3?token=1",
            directResolved);

        Assert.Equal("Ep 42 - Deep Dive", enriched.Title);
        Assert.Equal("https://is5-ssl.mzstatic.com/art/600x600bb.jpg", enriched.ThumbnailUrl);
        Assert.Equal("42:10", enriched.Duration);
        Assert.Equal("Tech Talk Show", enriched.Channel);
        Assert.True(enriched.IsAudioOnly);
        Assert.Equal("Ep 42 - Deep Dive", settings.OnlineVideoHistory[0].Title);

        // Non-direct resolutions must remain untouched.
        var nonDirect = new OnlineVideoResolution(
            "https://stream.example.com/1.m3u8",
            "Fresh Title",
            IsDirect: false,
            ThumbnailUrl: "https://img.example.com/fresh.jpg");
        Assert.Equal(
            nonDirect,
            OnlineMediaEngine.SyncOnlineVideoHistoryEntry(
                settings,
                "https://cdn.example.com/audio/ep42.mp3?token=1",
                nonDirect));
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
        Assert.NotNull(result.Qualities);
        Assert.Empty(result.Qualities);
    }

    [Fact]
    public async Task ResolveAsync_CachesByUrlOnlyAcrossQualityTiersAndInvalidateClearsEntries()
    {
        int run = 0;
        var statuses = new List<string>();
        var resolver = new OnlineVideoResolver(
            (_, _) =>
            {
                run++;
                string json = $$"""
                    {
                      "title": "Title {{run}}",
                      "formats": [
                        { "url": "https://stream.example.com/v{{run}}_720.mp4", "vcodec": "avc1", "acodec": "none", "width": 1280, "height": 720, "fps": 60, "protocol": "https", "ext": "mp4" },
                        { "url": "https://stream.example.com/v{{run}}_1080.mp4", "vcodec": "avc1", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" },
                        { "url": "https://stream.example.com/a{{run}}.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "protocol": "https", "ext": "m4a", "abr": 128 }
                      ]
                    }
                    """;
                return Task.FromResult((0, json, string.Empty));
            },
            (_, _) => Task.CompletedTask);

        string targetUrl = "https://www.youtube.com/watch?v=abc123";
        string otherUrl = "https://www.youtube.com/watch?v=xyz789";

        OnlineVideoResolution first1080 = await resolver.ResolveAsync(targetUrl, 1080, statuses.Add);
        OnlineVideoResolution cached720 = await resolver.ResolveAsync(targetUrl.ToUpperInvariant(), 720, statuses.Add);
        OnlineVideoResolution cached1080Again = await resolver.ResolveAsync(targetUrl, 1080, statuses.Add);
        OnlineVideoResolution other = await resolver.ResolveAsync(otherUrl, 1080, statuses.Add);

        Assert.Equal("Title 1", first1080.Title);
        Assert.Equal("https://stream.example.com/v1_1080.mp4", first1080.StreamUrl);
        Assert.Equal("https://stream.example.com/a1.m4a", first1080.AudioStreamUrl);
        Assert.False(first1080.IsDirect);
        Assert.Equal(2, first1080.Qualities!.Count);

        Assert.Equal("https://stream.example.com/v1_720.mp4", cached720.StreamUrl);
        Assert.Equal("https://stream.example.com/a1.m4a", cached720.AudioStreamUrl);
        Assert.Same(first1080.Qualities, cached720.Qualities);
        Assert.Equal(first1080, cached1080Again);

        Assert.Equal("Title 2", other.Title);
        Assert.Equal(["Loading...", "Loading..."], statuses);

        resolver.Invalidate(targetUrl.ToUpperInvariant());
        OnlineVideoResolution afterTargetedInvalidate = await resolver.ResolveAsync(targetUrl, 1080);
        OnlineVideoResolution otherStillCached = await resolver.ResolveAsync(otherUrl, 1080);

        Assert.Equal("Title 3", afterTargetedInvalidate.Title);
        Assert.Equal("https://stream.example.com/v3_1080.mp4", afterTargetedInvalidate.StreamUrl);
        Assert.Equal("Title 2", otherStillCached.Title);

        resolver.Invalidate();
        OnlineVideoResolution afterClearAll = await resolver.ResolveAsync(otherUrl, 1080);
        Assert.Equal("Title 4", afterClearAll.Title);
    }

    [Fact]
    public void BackdropCatalog_OnlineVideoQualitiesAndModes_MatchExpectedValues()
    {
        Assert.Contains(BackdropCatalog.Modes, m => m.BackdropType == "OnlineVideo" && m.Label == "MetroTube");

        Assert.Equal(4, BackdropCatalog.OnlineVideoQualities.Count);
        Assert.Equal(new OnlineVideoQualityOption(720, "720p"), BackdropCatalog.OnlineVideoQualities[0]);
        Assert.Equal(new OnlineVideoQualityOption(1080, "1080p"), BackdropCatalog.OnlineVideoQualities[1]);
        Assert.Equal(new OnlineVideoQualityOption(1440, "2K"), BackdropCatalog.OnlineVideoQualities[2]);
        Assert.Equal(new OnlineVideoQualityOption(2160, "4K"), BackdropCatalog.OnlineVideoQualities[3]);

        Assert.Equal(720, BackdropCatalog.NormalizeOnlineVideoHeight(720));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(1080));
        Assert.Equal(1440, BackdropCatalog.NormalizeOnlineVideoHeight(1440));
        Assert.Equal(2160, BackdropCatalog.NormalizeOnlineVideoHeight(2160));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(480));
        Assert.Equal(1080, BackdropCatalog.NormalizeOnlineVideoHeight(0));
    }

    [Theory]
    [InlineData("vcodec=avc1.64002A acodec=mp4a 1920x1080@60 proto=m3u8_native", 1080)]
    [InlineData("vcodec=vp9 1080x1920@60", 1080)]
    [InlineData("vcodec=vp9 720x1280@30", 720)]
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
        Assert.True(OnlineVideoResolver.VerifySha256Sums($"{actualHex}  yt-dlp_win.zip", filePath, "yt-dlp_win.zip"));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(wrongHashSums, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(missingEntrySums, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(string.Empty, filePath));
        Assert.False(OnlineVideoResolver.VerifySha256Sums(validSums, Path.Combine(_tempDir, "missing.exe")));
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
    [InlineData("http://127.0.0.1:12345/s/abc.mp4", null)]
    [InlineData("http://localhost:8080/s/abc.mp4", null)]
    [InlineData("https://cdn.example.com/video.mp4", "mms://cdn.example.com:443/video.mp4")]
    [InlineData("http://cdn.example.com/clip.webm?v=2", "mms://cdn.example.com:80/clip.webm?v=2")]
    public void WinInetVideoCacheCleaner_TryBuildWinInetMmsUrl_IgnoresLoopbackUrlsAndNormalizesRemoteHttpUrls(string? input, string? expected)
    {
        Assert.Equal(expected, MetroHub.Presentation.Media.WinInetVideoCacheCleaner.TryBuildWinInetMmsUrl(input));
    }

    [Theory]
    [InlineData("mms://rr1---sn-cvh.googlevideo.com:443/videoplayback?itag=315&id=1", true)]
    [InlineData("https://rr1---sn-cvh.googlevideo.com/videoplayback?itag=140&id=1", true)]
    [InlineData("https://example.com/assets/app.js", false)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_playlist/index.m3u8", false)]
    [InlineData(null, false)]
    public void WinInetVideoCacheCleaner_IsStreamingVideoCacheUrl_IdentifiesOnlyStreamingVideoEntries(string? url, bool expected)
    {
        Assert.Equal(expected, MetroHub.Presentation.Media.WinInetVideoCacheCleaner.IsStreamingVideoCacheUrl(url));
    }

    [Fact]
    public void WinInetVideoCacheCleaner_AreSameStreamingVideo_MatchesRedirectsWithoutCollidingAudioAndVideo()
    {
        string videoHttps = "https://rr2---sn-a.googlevideo.com/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&ip=1.2.3.4";
        string videoMmsSameHost = "mms://rr2---sn-a.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&ip=1.2.3.4";
        string videoMmsRedirected = "mms://rr1---sn-b.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=315&lmt=99";
        string audioMmsSameVideo = "mms://rr1---sn-b.googlevideo.com:443/videoplayback?expire=100&ei=E1&id=o-ABC&itag=140&ip=1.2.3.4";

        Assert.True(MetroHub.Presentation.Media.WinInetVideoCacheCleaner.AreSameStreamingVideo(videoMmsSameHost, videoHttps));
        Assert.True(MetroHub.Presentation.Media.WinInetVideoCacheCleaner.AreSameStreamingVideo(videoMmsRedirected, videoHttps));
        Assert.False(MetroHub.Presentation.Media.WinInetVideoCacheCleaner.AreSameStreamingVideo(audioMmsSameVideo, videoHttps));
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

            (int count, long bytes) = MetroHub.Presentation.Media.WinInetVideoCacheCleaner.DeleteOrphanedVideoFiles(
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

    [Theory]
    [InlineData("https://www.bilibili.com/en/video/BV1NBNJ62ED5/?p=2", "https://www.bilibili.com/video/BV1NBNJ62ED5/?p=2")]
    [InlineData("https://www.bilibili.com/zh-hans/video/BV1NBNJ62ED5/?p=3", "https://www.bilibili.com/video/BV1NBNJ62ED5/?p=3")]
    [InlineData("https://m.bilibili.com/video/BV1NBNJ62ED5/?p=2", "https://www.bilibili.com/video/BV1NBNJ62ED5/?p=2")]
    [InlineData("https://www.bilibili.com/festival/video/BV1NBNJ62ED5/", "https://www.bilibili.com/festival/video/BV1NBNJ62ED5/")]
    [InlineData("https://www.bilibili.com/cheese/video/BV1NBNJ62ED5/", "https://www.bilibili.com/cheese/video/BV1NBNJ62ED5/")]
    [InlineData("https://www.bilibili.tv/en/video/BV1NBNJ62ED5/?p=2", "https://www.bilibili.tv/en/video/BV1NBNJ62ED5/?p=2")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void CanonicalizeInputUrl_NormalizesBilibiliCnAndPreservesQueryAndOtherHosts(string input, string expected)
    {
        Assert.Equal(expected, OnlineVideoResolver.CanonicalizeInputUrl(input));
    }

    [Fact]
    public async Task ResolveAsync_UsesCanonicalBilibiliUrlForProcessAndCache()
    {
        var invokedUrls = new List<string>();
        const string jsonPayload = """
            {
              "title": "Bili Cache Test",
              "formats": [
                { "url": "https://cdn.bilivideo.com/v.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        var resolver = new OnlineVideoResolver(
            (psi, _) =>
            {
                invokedUrls.Add(psi.ArgumentList[^1]);
                return Task.FromResult((0, jsonPayload, string.Empty));
            },
            (_, _) => Task.CompletedTask);

        await resolver.ResolveAsync("https://m.bilibili.com/en/video/BV1NBNJ62ED5/?p=2");
        await resolver.ResolveAsync("https://www.bilibili.com/video/BV1NBNJ62ED5/?p=2");

        string invoked = Assert.Single(invokedUrls);
        Assert.Equal("https://www.bilibili.com/video/BV1NBNJ62ED5/?p=2", invoked);
    }

    [Theory]
    [InlineData("""{ "url": "https://player.bilibili.com/player.html?bvid=BV1NBNJ62ED5", "ext": "html" }""")]
    [InlineData("""{ "url": "https://player.bilibili.com/player.html?bvid=BV1NBNJ62ED5", "ext": "mp4" }""")]
    [InlineData("""{ "url": "https://cdn.example.com/thumb.jpg", "ext": "jpg" }""")]
    [InlineData("""{ "url": "https://cdn.example.com/audio.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a" }""")]
    [InlineData("""{ "url": "https://cdn.example.com/audio.m4a", "ext": "m4a" }""")]
    [InlineData("""{ "formats": [ { "url": "https://player.bilibili.com/player.htm", "vcodec": "avc1", "ext": "mp4", "height": 1080 }, { "url": "https://cdn.example.com/page", "vcodec": "avc1", "ext": "html", "height": 1080 } ] }""")]
    public void ParseYtDlpJson_RejectsNonMediaHtmlAndInvalidTopLevelFallbacks(string json)
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        Assert.Null(OnlineVideoResolver.ParseYtDlpJson(json, "bilibili.com", maxHeight: 1080, caps));
    }

    [Fact]
    public void ParseYtDlpJson_BilibiliDash_FollowsAv1HevcAvc1Hierarchy_AndSanitizesHeaders()
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        var noAv1Caps = new HardwareVideoCapabilities(false, true, true, true, true, true, true);
        var noHevcCaps = new HardwareVideoCapabilities(false, false, false, false, true, true, true);

        const string bilibiliDashJson = """
            {
              "title": "Bilibili 1080p",
              "http_headers": {
                "User-Agent": "Mozilla/5.0",
                "Referer": "https://www.bilibili.com/en/video/BV1NBNJ62ED5/",
                "Accept-Encoding": "gzip, deflate",
                "Host": "www.bilibili.com"
              },
              "formats": [
                {
                  "url": "https://cdn.bilivideo.com/1080_av01.mp4",
                  "vcodec": "av01.0.08M.08",
                  "acodec": "none",
                  "width": 1920,
                  "height": 1080,
                  "fps": 60,
                  "protocol": "https",
                  "ext": "mp4",
                  "tbr": 5500
                },
                {
                  "url": "https://cdn.bilivideo.com/1080_hev1.mp4",
                  "vcodec": "hev1.1.6.L120.90",
                  "acodec": "none",
                  "width": 1920,
                  "height": 1080,
                  "fps": 60,
                  "protocol": "https",
                  "ext": "mp4",
                  "tbr": 4500
                },
                {
                  "url": "https://cdn.bilivideo.com/1080_avc1.mp4",
                  "vcodec": "avc1.640032",
                  "acodec": "none",
                  "width": 1920,
                  "height": 1080,
                  "fps": 60,
                  "protocol": "https",
                  "ext": "MP4",
                  "tbr": 3200,
                  "http_headers": {
                    "referer": "https://www.bilibili.com/video/BV1NBNJ62ED5/",
                    "Connection": "keep-alive",
                    "Host": "cdn.bilivideo.com"
                  }
                },
                {
                  "url": "https://cdn.bilivideo.com/audio.m4s",
                  "vcodec": "none",
                  "acodec": "mp4a.40.2",
                  "protocol": "https",
                  "ext": "M4A",
                  "abr": 192,
                  "http_headers": {
                    "Accept-Encoding": "identity",
                    "Host": "cdn.bilivideo.com"
                  }
                }
              ]
            }
            """;

        OnlineVideoResolution? resolvedAv1 = OnlineVideoResolver.ParseYtDlpJson(bilibiliDashJson, "bilibili.com", maxHeight: 1080, caps);
        Assert.NotNull(resolvedAv1);
        Assert.Equal("https://cdn.bilivideo.com/1080_av01.mp4", resolvedAv1.StreamUrl);
        Assert.Equal("https://cdn.bilivideo.com/audio.m4s", resolvedAv1.AudioStreamUrl);

        OnlineVideoResolution? resolvedHevc = OnlineVideoResolver.ParseYtDlpJson(bilibiliDashJson, "bilibili.com", maxHeight: 1080, noAv1Caps);
        Assert.NotNull(resolvedHevc);
        Assert.Equal("https://cdn.bilivideo.com/1080_hev1.mp4", resolvedHevc.StreamUrl);
        Assert.Equal("https://cdn.bilivideo.com/audio.m4s", resolvedHevc.AudioStreamUrl);

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(bilibiliDashJson, "bilibili.com", maxHeight: 1080, noHevcCaps);
        Assert.NotNull(resolved);
        Assert.Equal("https://cdn.bilivideo.com/1080_avc1.mp4", resolved.StreamUrl);
        Assert.Equal("mp4", resolved.FileExtension);
        Assert.Equal("https://cdn.bilivideo.com/audio.m4s", resolved.AudioStreamUrl);
        Assert.Equal("m4a", resolved.AudioFileExtension);
        Assert.Equal("Split M4A (mp4a.40.2), 192 kbps", resolved.AudioMeta);

        Assert.NotNull(resolved.HttpHeaders);
        Assert.Equal("Mozilla/5.0", resolved.HttpHeaders["User-Agent"]);
        Assert.Equal("https://www.bilibili.com/video/BV1NBNJ62ED5/", resolved.HttpHeaders["Referer"]);
        Assert.False(resolved.HttpHeaders.ContainsKey("Accept-Encoding"));
        Assert.False(resolved.HttpHeaders.ContainsKey("Host"));
        Assert.False(resolved.HttpHeaders.ContainsKey("Connection"));

        Assert.NotNull(resolved.AudioHttpHeaders);
        Assert.Equal("Mozilla/5.0", resolved.AudioHttpHeaders["User-Agent"]);
        Assert.Equal("https://www.bilibili.com/en/video/BV1NBNJ62ED5/", resolved.AudioHttpHeaders["Referer"]);
        Assert.False(resolved.AudioHttpHeaders.ContainsKey("Accept-Encoding"));
        Assert.False(resolved.AudioHttpHeaders.ContainsKey("Host"));

        Assert.True(OnlineVideoResolver.NeedsHeaderProxy(resolved.HttpHeaders));
        Assert.True(OnlineVideoResolver.NeedsHeaderProxy(resolved.AudioHttpHeaders));
        Assert.True(OnlineVideoResolver.NeedsHeaderProxy(new Dictionary<string, string> { ["X-Custom"] = "1" }));
        Assert.False(OnlineVideoResolver.NeedsHeaderProxy(new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" }));
        Assert.False(OnlineVideoResolver.NeedsHeaderProxy(null));
    }

    [Fact]
    public void ParseYtDlpJson_PrefersDirectMp4aAudioOverM3u8Audio_AndStripsRangeHeaders()
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        const string json = """
            {
              "title": "Audio Rank Test",
              "http_headers": { "Referer": "https://example.com/", "Range": "bytes=0-1", "Proxy-Connection": "keep-alive", "Content-Length": "99" },
              "formats": [
                { "url": "https://cdn.example.com/v.mp4", "vcodec": "avc1.64002a", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "protocol": "https", "ext": "mp4" },
                { "url": "https://cdn.example.com/a.m3u8", "vcodec": "none", "acodec": "mp4a.40.2", "protocol": "m3u8_native", "ext": "mp4", "abr": 256 },
                { "url": "https://cdn.example.com/a.mp4", "vcodec": "none", "acodec": "mp4a.40.2", "protocol": "https", "ext": "mp4", "abr": 128 }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(json, "example.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved);
        Assert.Equal("https://cdn.example.com/a.mp4", resolved.AudioStreamUrl);
        Assert.NotNull(resolved.HttpHeaders);
        Assert.False(resolved.HttpHeaders.ContainsKey("Range"));
        Assert.False(resolved.HttpHeaders.ContainsKey("Proxy-Connection"));
        Assert.False(resolved.HttpHeaders.ContainsKey("Content-Length"));
    }

    [Fact]
    public void ParseYtDlpJson_RumbleStyleHlsWithoutVcodec_SelectsMuxedVideoAndSkipsTimeline()
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        const string rumbleJson = """
            {
              "title": "Rumble Video",
              "formats": [
                { "url": "https://cdn.example.com/audio.aac", "vcodec": "none", "acodec": "aac", "protocol": "https", "ext": "aac", "abr": 192 },
                { "url": "https://cdn.example.com/timeline.mp4", "format_note": "Timeline", "vcodec": null, "acodec": "none", "video_ext": "mp4", "width": 320, "height": 180, "protocol": "https", "ext": "mp4", "tbr": 11 },
                { "url": "https://cdn.example.com/clip.tar?r_file=chunklist.m3u8", "vcodec": null, "acodec": null, "video_ext": "mp4", "width": 1280, "height": 720, "protocol": "m3u8_native", "ext": "mp4", "tbr": 2080 }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(rumbleJson, "rumble.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved);
        Assert.Equal("https://cdn.example.com/clip.tar?r_file=chunklist.m3u8", resolved.StreamUrl);
        Assert.Null(resolved.AudioStreamUrl);
    }

    [Fact]
    public async Task ResolveAsync_YouTubeUrl_PassesFormatsIncompleteAndQuickJsWhenPresent()
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string qjsPath = AppPaths.QuickJsExePath;
        bool createdTempQjs = false;
        if (!File.Exists(qjsPath))
        {
            await File.WriteAllBytesAsync(qjsPath, [0x4D, 0x5A]);
            createdTempQjs = true;
        }

        try
        {
            ProcessStartInfo? capturedPsi = null;
            const string jsonPayload = """
                {
                  "title": "YT Live",
                  "is_live": true,
                  "formats": [
                    { "url": "https://hls.example.com/1080.m3u8", "vcodec": "avc1.640028", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 30, "protocol": "m3u8_native", "ext": "mp4" }
                  ]
                }
                """;

            var resolver = new OnlineVideoResolver(
                (psi, _) =>
                {
                    capturedPsi = psi;
                    return Task.FromResult((0, jsonPayload, string.Empty));
                },
                (_, _) => Task.CompletedTask,
                () => null);

            resolver.PreferDefaultClientFallback("https://www.youtube.com/watch?v=live4ktest");
            await resolver.ResolveAsync("https://www.youtube.com/watch?v=live4ktest");

            Assert.NotNull(capturedPsi);
            int extArgIdx = capturedPsi.ArgumentList.IndexOf("--extractor-arg");
            Assert.True(extArgIdx >= 0 && extArgIdx + 1 < capturedPsi.ArgumentList.Count);
            Assert.Equal("youtube:formats=incomplete", capturedPsi.ArgumentList[extArgIdx + 1]);

            Assert.Contains("--no-js-runtimes", capturedPsi.ArgumentList);
            int jsIdx = capturedPsi.ArgumentList.IndexOf("--js-runtimes");
            Assert.True(jsIdx >= 0 && jsIdx + 1 < capturedPsi.ArgumentList.Count);
            Assert.Equal($"quickjs:{qjsPath}", capturedPsi.ArgumentList[jsIdx + 1]);
        }
        finally
        {
            if (createdTempQjs && File.Exists(qjsPath))
            {
                File.Delete(qjsPath);
            }
        }
    }

    [Fact]
    public async Task ResolveAsync_YouTubeUrl_PassesNodeBeforeQuickJsWhenNodeDetected()
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string qjsPath = AppPaths.QuickJsExePath;
        bool createdTempQjs = false;
        if (!File.Exists(qjsPath))
        {
            await File.WriteAllBytesAsync(qjsPath, [0x4D, 0x5A]);
            createdTempQjs = true;
        }

        try
        {
            ProcessStartInfo? capturedPsi = null;
            const string jsonPayload = """
                {
                  "title": "YT Live",
                  "is_live": true,
                  "formats": [
                    { "url": "https://hls.example.com/1080.m3u8", "vcodec": "avc1.640028", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 30, "protocol": "m3u8_native", "ext": "mp4" }
                  ]
                }
                """;
            const string fakeNodePath = @"D:\node\node.exe";

            var resolver = new OnlineVideoResolver(
                (psi, _) =>
                {
                    capturedPsi = psi;
                    return Task.FromResult((0, jsonPayload, string.Empty));
                },
                (_, _) => Task.CompletedTask,
                () => fakeNodePath);

            resolver.PreferDefaultClientFallback("https://www.youtube.com/watch?v=live4ktest");
            await resolver.ResolveAsync("https://www.youtube.com/watch?v=live4ktest");

            Assert.NotNull(capturedPsi);
            int noJsIdx = capturedPsi.ArgumentList.IndexOf("--no-js-runtimes");
            Assert.True(noJsIdx >= 0);
            Assert.Equal("--js-runtimes", capturedPsi.ArgumentList[noJsIdx + 1]);
            Assert.Equal($"node:{fakeNodePath}", capturedPsi.ArgumentList[noJsIdx + 2]);
            Assert.Equal("--js-runtimes", capturedPsi.ArgumentList[noJsIdx + 3]);
            Assert.Equal($"quickjs:{qjsPath}", capturedPsi.ArgumentList[noJsIdx + 4]);
        }
        finally
        {
            if (createdTempQjs && File.Exists(qjsPath))
            {
                File.Delete(qjsPath);
            }
        }
    }

    [Fact]
    public void FindHighestSemverNode_PicksHighestValidSemverOverAlphabeticalAndMissingExe()
    {
        string fnmVersions = Path.Combine(_tempDir, "fnm", "node-versions");
        foreach (string ver in new[] { "v9.9.0", "v20.11.0", "v22.14.0", "v24.1.0-rc.1" })
        {
            string installDir = Path.Combine(fnmVersions, ver, "installation");
            Directory.CreateDirectory(installDir);
            File.WriteAllBytes(Path.Combine(installDir, "node.exe"), [0x4D, 0x5A]);
        }

        // Folder without node.exe must be ignored even though v25 > v24.
        Directory.CreateDirectory(Path.Combine(fnmVersions, "v25.0.0", "installation"));

        var best = OnlineVideoResolver.FindHighestSemverNode(fnmVersions, @"installation\node.exe");

        Assert.NotNull(best);
        Assert.Equal(new Version(24, 1, 0), best.Value.Version);
        Assert.Equal(Path.Combine(fnmVersions, "v24.1.0-rc.1", "installation", "node.exe"), best.Value.ExePath);
    }

    [Fact]
    public void ParseYtDlpJson_LiveYouTubeWithAdaptiveWebm_Includes4KAnd2KWithLiveProxyAndKeeps1080pHls()
    {
        var caps = new HardwareVideoCapabilities(false, true, true, true, true, true, true);
        const string ytLiveJson = """
            {
              "title": "Phuket Live 4K",
              "is_live": true,
              "formats": [
                { "url": "https://a.example.com/140", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 },
                { "url": "https://hls.example.com/720.m3u8", "vcodec": "avc1.4d401f", "acodec": "mp4a.40.2", "width": 1280, "height": 720, "fps": 30, "protocol": "m3u8_native", "ext": "mp4", "tbr": 2448 },
                { "url": "https://hls.example.com/1080.m3u8", "vcodec": "avc1.640028", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 30, "protocol": "m3u8_native", "ext": "mp4", "tbr": 4561 },
                { "url": "https://v.example.com/1440_vp9", "vcodec": "vp9", "acodec": "none", "width": 2560, "height": 1440, "fps": 30, "protocol": "https", "ext": "webm", "tbr": 6016 },
                { "url": "https://v.example.com/2160_vp9", "vcodec": "vp9", "acodec": "none", "width": 3840, "height": 2160, "fps": 30, "protocol": "https", "ext": "webm", "tbr": 12016 }
              ]
            }
            """;

        OnlineVideoResolution? resolved4k = OnlineVideoResolver.ParseYtDlpJson(ytLiveJson, "youtube.com", maxHeight: 2160, caps);
        Assert.NotNull(resolved4k);
        Assert.True(resolved4k.IsLive);
        Assert.Equal("https://v.example.com/2160_vp9", resolved4k.StreamUrl);
        Assert.True(resolved4k.RequiresLiveSegmentProxy);
        Assert.Equal("https://a.example.com/140", resolved4k.AudioStreamUrl);
        Assert.Equal("m4a", resolved4k.AudioFileExtension);
        Assert.Equal(4, resolved4k.Qualities!.Count);
        Assert.Equal(2160, resolved4k.Qualities[0].Height);
        Assert.True(resolved4k.Qualities[0].RequiresLiveSegmentProxy);
        Assert.True(resolved4k.Qualities[0].UsesSplitAudio);
        Assert.Equal(1440, resolved4k.Qualities[1].Height);
        Assert.True(resolved4k.Qualities[1].RequiresLiveSegmentProxy);
        Assert.True(resolved4k.Qualities[1].UsesSplitAudio);
        Assert.Equal(1080, resolved4k.Qualities[2].Height);
        Assert.False(resolved4k.Qualities[2].RequiresLiveSegmentProxy);
        Assert.False(resolved4k.Qualities[2].UsesSplitAudio);
        Assert.Equal(720, resolved4k.Qualities[3].Height);
        Assert.False(resolved4k.Qualities[3].RequiresLiveSegmentProxy);
        Assert.False(resolved4k.Qualities[3].UsesSplitAudio);

        OnlineVideoResolution? resolved1080 = OnlineVideoResolver.ParseYtDlpJson(ytLiveJson, "youtube.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved1080);
        Assert.Equal("https://hls.example.com/1080.m3u8", resolved1080.StreamUrl);
        Assert.False(resolved1080.RequiresLiveSegmentProxy);
        Assert.Null(resolved1080.AudioStreamUrl);
    }

    [Fact]
    public void ParseYtDlpJson_SkipsAc3AndEc3AudioAndSelectsAacOverHigherBitrateAc3()
    {
        var caps = new HardwareVideoCapabilities(false, true, true, true, true, true, true);
        const string json = """
            {
              "title": "Dolby Live 4K60",
              "is_live": true,
              "formats": [
                { "url": "https://a.example.com/140", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 144 },
                { "url": "https://a.example.com/380", "vcodec": "none", "acodec": "ac-3", "ext": "m4a", "protocol": "https", "abr": 400 },
                { "url": "https://a.example.com/ec3", "vcodec": "none", "acodec": "ec-3", "ext": "m4a", "protocol": "https", "abr": 768 },
                { "url": "https://hls.example.com/1080.m3u8", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "fps": 60, "protocol": "m3u8_native", "ext": "mp4" },
                { "url": "https://v.example.com/2160_vp9", "vcodec": "vp9", "acodec": "none", "width": 3840, "height": 2160, "fps": 60, "protocol": "https", "ext": "webm", "tbr": 18016 }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(json, "youtube.com", maxHeight: 2160, caps);
        Assert.NotNull(resolved);
        Assert.Equal("https://a.example.com/140", resolved.AudioStreamUrl);
        Assert.Contains("144 kbps", resolved.AudioMeta);
    }

    [Fact]
    public void ExtractAndInstallYtDlp_ExtractsPackageReplacesStaleFilesAndRemovesLegacyExe()
    {
        string targetDir = Path.Combine(_tempDir, "tools", "yt-dlp");
        string legacyExe = Path.Combine(_tempDir, "tools", "yt-dlp.exe");
        Directory.CreateDirectory(Path.Combine(targetDir, "_internal"));
        File.WriteAllText(Path.Combine(targetDir, "_internal", "stale.dll"), "old");
        File.WriteAllText(legacyExe, "legacy-onefile");

        string zipPath = Path.Combine(_tempDir, "yt-dlp_win.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry exeEntry = archive.CreateEntry("yt-dlp.exe");
            using (var writer = new StreamWriter(exeEntry.Open()))
            {
                writer.Write("new-exe");
            }

            ZipArchiveEntry pydEntry = archive.CreateEntry("_internal/python314.dll");
            using (var writer = new StreamWriter(pydEntry.Open()))
            {
                writer.Write("python-dll");
            }
        }

        OnlineVideoResolver.ExtractAndInstallYtDlp(zipPath, targetDir, legacyExe);

        Assert.Equal("new-exe", File.ReadAllText(Path.Combine(targetDir, "yt-dlp.exe")));
        Assert.Equal("python-dll", File.ReadAllText(Path.Combine(targetDir, "_internal", "python314.dll")));
        Assert.False(File.Exists(Path.Combine(targetDir, "_internal", "stale.dll")));
        Assert.False(File.Exists(legacyExe));
    }

    [Fact]
    public void SanitizeTitle_StripsEmojisAndSymbols_PreservesAccentsAndCjk()
    {
        Assert.Equal(
            "Mambo Beach | Cura\u00E7ao | LIVE Cam",
            OnlineVideoResolver.SanitizeTitle("🌴 Mambo Beach | Curac\u0327ao | LIVE Cam"));
        Assert.Equal(
            "BAR CAM LIVE | $100",
            OnlineVideoResolver.SanitizeTitle("BAR CAM 🪩❤️🏴\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F👍🏽 LIVE | $100 ♡"));
        Assert.Equal(
            "Tokyo Live Camera 東京ライブカメラ",
            OnlineVideoResolver.SanitizeTitle("Tokyo Live Camera 東京ライブカメラ 🎬"));
        Assert.Equal(
            "1. Chill Vibes",
            OnlineVideoResolver.SanitizeTitle("1️⃣. Chill Vibes"));
        Assert.Equal(
            "🎬🌴",
            OnlineVideoResolver.SanitizeTitle("  🎬🌴  "));
    }

    [Fact]
    public void ParseYtDlpJson_SanitizesResolvedTitle()
    {
        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        const string json = """
            {
              "title": "🌴 Amazon 4K (Live) 🌎 The Living Heart ♡",
              "formats": [
                { "url": "https://cdn.example.com/1080.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(json, "example.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved);
        Assert.Equal("Amazon 4K (Live) The Living Heart", resolved.Title);
    }

    [Fact]
    public void FormatFriendlyCodec_And_ParseYtDlpJson_ExtractsBitrateRangeAndSize()
    {
        Assert.Equal("AV1", OnlineVideoResolver.FormatFriendlyCodec("av01.0.08M.08"));
        Assert.Equal("HEVC (H.265)", OnlineVideoResolver.FormatFriendlyCodec("hev1.1.6.L120.90"));
        Assert.Equal("AVC (H.264)", OnlineVideoResolver.FormatFriendlyCodec("avc1.64002a"));
        Assert.Equal("VP9", OnlineVideoResolver.FormatFriendlyCodec("vp09.00.41.08"));
        Assert.Equal("Opus", OnlineVideoResolver.FormatFriendlyCodec("opus"));
        Assert.Equal("AAC", OnlineVideoResolver.FormatFriendlyCodec("mp4a.40.2"));
        Assert.Equal("None", OnlineVideoResolver.FormatFriendlyCodec("none"));

        var caps = new HardwareVideoCapabilities(true, true, true, true, true, true, true);
        const string json = """
            {
              "title": "Telemetry Test",
              "formats": [
                { "url": "https://cdn.example.com/v1080.mp4", "vcodec": "avc1.64002a", "acodec": "none", "width": 1920, "height": 1080, "fps": 60, "tbr": 4820.4, "dynamic_range": "SDR", "filesize": 209715200, "protocol": "https", "ext": "mp4" },
                { "url": "https://cdn.example.com/a.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "abr": 192, "filesize_approx": 5242880, "protocol": "https", "ext": "m4a" }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(json, "example.com", maxHeight: 1080, caps);
        Assert.NotNull(resolved);
        Assert.Equal("mp4a.40.2", resolved.AudioCodec);
        Assert.Equal(192, resolved.AudioBitrateKbps);
        Assert.Equal(5242880L, resolved.AudioFileSizeBytes);
        Assert.NotNull(resolved.Qualities);
        ResolvedVideoQuality q = Assert.Single(resolved.Qualities);
        Assert.Equal(60, q.Fps);
        Assert.Equal(4820.4, q.VideoBitrateKbps);
        Assert.Equal("SDR", q.DynamicRange);
        Assert.Equal(209715200L, q.FileSizeBytes);
    }

    [Theory]
    [InlineData("ERROR: [youtube] _9F3Z-EBCJA: Sign in to confirm you’re not a bot.")]
    [InlineData("ERROR: [youtube] _9F3Z-EBCJA: Sign in to confirm you're not a bot.")]
    public async Task ResolveAsync_YouTubeBotCheck_ReturnsFriendlyMessageAndAppliesCooldown(string stderr)
    {
        int calls = 0;
        var resolver = new OnlineVideoResolver(
            processRunner: (_, _) =>
            {
                calls++;
                return Task.FromResult((1, string.Empty, stderr));
            },
            ensureHelper: (_, _) => Task.CompletedTask);

        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync("https://www.youtube.com/watch?v=_9F3Z-EBCJA"));
        Assert.Equal(OnlineVideoResolver.BotBlockMessage, ex1.Message);
        Assert.Equal(1, calls);

        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync("https://www.youtube.com/watch?v=wEJoxBDrTUY"));
        Assert.Equal(OnlineVideoResolver.BotBlockMessage, ex2.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ResolveAsync_CancelledDuringDebounce_DoesNotLaunchProcess()
    {
        int calls = 0;
        var resolver = new OnlineVideoResolver(
            processRunner: (_, _) =>
            {
                calls++;
                return Task.FromResult((0, "{}", string.Empty));
            },
            ensureHelper: (_, _) => Task.CompletedTask,
            resolveDebounce: TimeSpan.FromMilliseconds(200));

        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ", ct: cts.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ResolveAsync_PersistsCacheToDisk_AndReusesAcrossInstances()
    {
        string cacheFile = Path.Combine(_tempDir, "resolve_cache.json");
        const string json = """
            {
              "title": "Persisted Test",
              "formats": [
                { "url": "https://cdn.example.com/1080.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        int firstCalls = 0;
        var first = new OnlineVideoResolver(
            processRunner: (_, _) =>
            {
                firstCalls++;
                return Task.FromResult((0, json, string.Empty));
            },
            ensureHelper: (_, _) => Task.CompletedTask,
            cacheFilePath: cacheFile);

        OnlineVideoResolution r1 = await first.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        Assert.Equal(1, firstCalls);
        Assert.Equal("Persisted Test", r1.Title);
        Assert.True(File.Exists(cacheFile));

        int secondCalls = 0;
        var second = new OnlineVideoResolver(
            processRunner: (_, _) =>
            {
                secondCalls++;
                return Task.FromResult((1, string.Empty, "should not run"));
            },
            ensureHelper: (_, _) => Task.CompletedTask,
            cacheFilePath: cacheFile);

        OnlineVideoResolution r2 = await second.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        Assert.Equal(0, secondCalls);
        Assert.Equal("Persisted Test", r2.Title);
        Assert.Equal("https://cdn.example.com/1080.mp4", r2.StreamUrl);
    }

    [Theory]
    [InlineData("https://rr2.googlevideo.com/videoplayback?expire=1797636442&itag=248", 1797636442L)]
    [InlineData("https://rr2.googlevideo.com/videoplayback?itag=248&expire=1797636442&id=abc", 1797636442L)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_playlist/expire/1797636442/id/abc", 1797636442L)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/expire/1797636442", 1797636442L)]
    [InlineData("https://rr2.googlevideo.com/videoplayback?expire=bad&expire=1797636442", 1797636442L)]
    [InlineData("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8?expires=1798629794&Key-Pair-Id=K1", 1798629794L)]
    [InlineData("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8?foo=1&expires=1798629794&Policy=eyJTdGF0ZW1lbnQiOlt7IkNvbmRpdGlvbiI6eyJEYXRlTGVzc1RoYW4iOnsiQVdTOkVwb2NoVGltZSI6MTc5ODYyMjcxNH19fV19", 1798622714L)]
    [InlineData("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8?Policy=not-valid-base64!!!", null)]
    [InlineData("https://rr2.googlevideo.com/videoplayback?myexpire=1797636442", null)]
    [InlineData("https://rr2.googlevideo.com/videoplayback?expire=1797636442abc", null)]
    [InlineData("https://cdn.example.com/video.mp4#expire=1797636442", null)]
    [InlineData("https://cdn.example.com/video.mp4?expire=123", null)]
    [InlineData("https://cdn.example.com/video.mp4", null)]
    public void TryExtractUrlExpiryUtc_ParsesValidQueryAndPathTokensOnly(string url, long? expectedEpoch)
    {
        DateTime? actual = OnlineVideoResolver.TryExtractUrlExpiryUtc(url);
        DateTime? expected = expectedEpoch.HasValue
            ? DateTimeOffset.FromUnixTimeSeconds(expectedEpoch.Value).UtcDateTime
            : null;
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ResolveAsync_SkipsCaching_WhenVideoOrAudioExpiresWithinSafetyBuffer()
    {
        long sixHours = DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds();
        long fiveMinutes = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        string json = $$"""
            {
              "title": "Soon Expiring Audio",
              "formats": [
                { "url": "https://rr2.googlevideo.com/videoplayback?expire={{sixHours}}&itag=248", "vcodec": "vp9", "acodec": "none", "width": 1920, "height": 1080, "protocol": "https", "ext": "webm" },
                { "url": "https://rr2.googlevideo.com/videoplayback?expire={{fiveMinutes}}&itag=140", "vcodec": "none", "acodec": "mp4a.40.2", "protocol": "https", "ext": "m4a", "abr": 128 }
              ]
            }
            """;

        string cacheFile = Path.Combine(_tempDir, "expiring_cache.json");
        int calls = 0;
        var resolver = new OnlineVideoResolver(
            processRunner: (_, _) =>
            {
                calls++;
                return Task.FromResult((0, json, string.Empty));
            },
            ensureHelper: (_, _) => Task.CompletedTask,
            cacheFilePath: cacheFile);

        await resolver.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        await resolver.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        Assert.Equal(2, calls);
        Assert.False(File.Exists(cacheFile));
    }

    [Fact]
    public async Task ResolveAsync_UsesUrlExpireMinusBuffer_ForPersistedCacheEntry()
    {
        DateTimeOffset targetExpire = DateTimeOffset.UtcNow.AddHours(6);
        long sixHours = targetExpire.ToUnixTimeSeconds();
        string json = $$"""
            {
              "title": "Six Hour Stream",
              "formats": [
                { "url": "https://rr2.googlevideo.com/videoplayback?expire={{sixHours}}&itag=22", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        string cacheFile = Path.Combine(_tempDir, "six_hour_cache.json");
        var resolver = new OnlineVideoResolver(
            processRunner: (_, _) => Task.FromResult((0, json, string.Empty)),
            ensureHelper: (_, _) => Task.CompletedTask,
            cacheFilePath: cacheFile);

        await resolver.ResolveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cacheFile));
        DateTime storedExpiry = doc.RootElement[0].GetProperty("ExpiresAtUtc").GetDateTime();
        DateTime expected = DateTimeOffset.FromUnixTimeSeconds(sixHours).UtcDateTime.AddMinutes(-10);
        Assert.Equal(expected, storedExpiry);
    }

    [Fact]
    public async Task VisionOsPreferred_FallbackToDefaultClient_AppliesOnlyToMarkedYouTubeUrl_AndSurvivesInvalidate()
    {
        const string json = """
            {
              "title": "Client Flag Test",
              "formats": [
                { "url": "https://cdn.example.com/1080.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        var capturedArgs = new List<string>();
        var resolver = new OnlineVideoResolver(
            processRunner: (psi, _) =>
            {
                capturedArgs.Add(string.Join(" ", psi.ArgumentList));
                return Task.FromResult((0, json, string.Empty));
            },
            ensureHelper: (_, _) => Task.CompletedTask);

        const string markedUrl = "https://www.youtube.com/watch?v=_9F3Z-EBCJA";
        const string normalUrl = "https://www.youtube.com/watch?v=wEJoxBDrTUY";

        resolver.PreferDefaultClientFallback(markedUrl);
        resolver.Invalidate(markedUrl);

        await resolver.ResolveAsync(markedUrl);
        await resolver.ResolveAsync(normalUrl);

        Assert.Equal(2, capturedArgs.Count);
        Assert.Contains("youtube:formats=incomplete", capturedArgs[0]);
        Assert.DoesNotContain("visionos", capturedArgs[0]);
        Assert.Contains("youtube:player_client=visionos;formats=incomplete", capturedArgs[1]);
        Assert.Contains("--no-js-runtimes", capturedArgs[1]);
        Assert.DoesNotContain("--js-runtimes", capturedArgs[1]);
    }

    [Fact]
    public async Task ResolveAsync_VisionOsEmptyFormats_RetriesOnceWithDefaultClientAndRemembersUrl()
    {
        const string validJson = """
            {
              "title": "Fallback Test",
              "formats": [
                { "url": "https://cdn.example.com/1080.mp4", "vcodec": "avc1.64002a", "acodec": "mp4a.40.2", "width": 1920, "height": 1080, "protocol": "https", "ext": "mp4" }
              ]
            }
            """;

        var capturedArgs = new List<string>();
        int call = 0;
        var resolver = new OnlineVideoResolver(
            processRunner: (psi, _) =>
            {
                capturedArgs.Add(string.Join(" ", psi.ArgumentList));
                call++;
                return Task.FromResult(call == 1
                    ? (0, """{"title":"No Formats","formats":[]}""", string.Empty)
                    : (0, validJson, string.Empty));
            },
            ensureHelper: (_, _) => Task.CompletedTask);

        const string url = "https://www.youtube.com/watch?v=fallback123";
        var result = await resolver.ResolveAsync(url);

        Assert.Equal("Fallback Test", result.Title);
        Assert.Equal(2, capturedArgs.Count);
        Assert.Contains("youtube:player_client=visionos;formats=incomplete", capturedArgs[0]);
        Assert.Contains("youtube:formats=incomplete", capturedArgs[1]);
        Assert.DoesNotContain("visionos", capturedArgs[1]);

        resolver.Invalidate(url);
        await resolver.ResolveAsync(url);
        Assert.Equal(3, capturedArgs.Count);
        Assert.DoesNotContain("visionos", capturedArgs[2]);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", true, "https://www.youtube.com/watch?v=abc")]
    [InlineData("http://cdn.example.com/loop.mp4", true, "http://cdn.example.com/loop.mp4")]
    [InlineData("youtube.com/watch?v=abc", true, "https://youtube.com/watch?v=abc")]
    [InlineData("music.youtube.com/watch?v=abc", true, "https://music.youtube.com/watch?v=abc")]
    [InlineData("youtu.be/dQw4w9WgXcQ", true, "https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("twitch.tv/lofi", true, "https://twitch.tv/lofi")]
    [InlineData("bilibili.com/video/BV1", true, "https://bilibili.com/video/BV1")]
    [InlineData("vimeo.com/12345", true, "https://vimeo.com/12345")]
    [InlineData("www.vimeo.com/12345", true, "https://www.vimeo.com/12345")]
    [InlineData("4k tokyo rain walk", false, "")]
    [InlineData("youtube.com tutorial", false, "")]
    [InlineData("   ", false, "")]
    public void TryNormalizeInputUrl_DistinguishesUrlsFromSearchQueries(string input, bool expectedIsUrl, string expectedUrl)
    {
        bool actual = OnlineVideoResolver.TryNormalizeInputUrl(input, out string normalized);
        Assert.Equal(expectedIsUrl, actual);
        Assert.Equal(expectedUrl, normalized);
    }

    [Fact]
    public void ParseYouTubeSearchPageJson_ParsesFieldsLiveUpcomingThumbContinuationAndDedupes()
    {
        const string page1 = """
            {
              "contents": {
                "items": [
                  {
                    "videoRenderer": {
                      "videoId": "vid123",
                      "title": { "runs": [{ "text": "ＧＴＡ\u200E ＩＶ Theme" }] },
                      "ownerText": { "runs": [{ "text": "𝖑𝖎𝖑𝖘𝖑𝖔𝖜𝖌𝖔𝖉." }] },
                      "lengthText": { "simpleText": "1:02:05" },
                      "shortViewCountText": { "simpleText": "44.5M views" },
                      "publishedTimeText": { "simpleText": "14 years ago" },
                      "thumbnail": {
                        "thumbnails": [
                          { "url": "https://i.ytimg.com/vi/vid123/default.jpg", "width": 168 },
                          { "url": "https://i.ytimg.com/vi_webp/vid123/mqdefault.webp", "width": 320 },
                          { "url": "https://i.ytimg.com/vi/vid123/hqdefault.jpg", "width": 480 },
                          { "url": "https://i.ytimg.com/vi/vid123/mqdefault.jpg", "width": 320 },
                          { "url": "https://i.ytimg.com/vi/vid123/hq720.jpg", "width": 1280 }
                        ]
                      }
                    }
                  },
                  {
                    "videoRenderer": {
                      "videoId": "live123",
                      "title": { "runs": [{ "text": "Shibuya Live Cam" }] },
                      "ownerText": { "runs": [{ "text": "LiveCam" }] },
                      "shortViewCountText": { "runs": [{ "text": "304" }, { "text": " watching" }] },
                      "publishedTimeText": { "simpleText": "ignored" },
                      "badges": [{ "metadataBadgeRenderer": { "style": "BADGE_STYLE_TYPE_LIVE_NOW" } }],
                      "thumbnail": { "thumbnails": [{ "url": "https://i.ytimg.com/vi/live123/hqdefault.jpg", "width": 480 }] }
                    }
                  },
                  {
                    "videoRenderer": {
                      "videoId": "up1",
                      "title": { "runs": [{ "text": "Upcoming" }] },
                      "upcomingEventData": { "startTime": "9999999999" }
                    }
                  },
                  {
                    "videoRenderer": {
                      "videoId": "bad/id",
                      "title": { "runs": [{ "text": "Bad Id" }] }
                    }
                  },
                  {
                    "videoRenderer": {
                      "videoId": "vid123",
                      "title": { "runs": [{ "text": "Duplicate" }] }
                    }
                  },
                  {
                    "continuationItemRenderer": {
                      "continuationEndpoint": {
                        "continuationCommand": { "token": "NEXT_TOKEN_1" }
                      }
                    }
                  }
                ]
              }
            }
            """;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        (List<OnlineVideoSearchResult> results, string? nextToken) = OnlineVideoResolver.ParseYouTubeSearchPageJson(page1, seen);
        Assert.Equal(2, results.Count);
        Assert.Equal("NEXT_TOKEN_1", nextToken);

        Assert.Equal("https://www.youtube.com/watch?v=vid123", results[0].Url);
        Assert.Equal("GTA IV Theme", results[0].Title);
        Assert.Equal("lilslowgod.", results[0].Channel);
        Assert.Equal("1:02:05", results[0].Duration);
        Assert.Equal("44.5M views", results[0].ViewCount);
        Assert.Equal("14 years ago", results[0].UploadedAgo);
        Assert.False(results[0].IsLive);
        Assert.Equal("https://i.ytimg.com/vi/vid123/mqdefault.jpg", results[0].ThumbnailUrl);

        Assert.Equal("https://www.youtube.com/watch?v=live123", results[1].Url);
        Assert.Null(results[1].Duration);
        Assert.Equal("304 watching", results[1].ViewCount);
        Assert.Null(results[1].UploadedAgo);
        Assert.True(results[1].IsLive);
        Assert.Equal("https://i.ytimg.com/vi/live123/mqdefault.jpg", results[1].ThumbnailUrl);

        const string page2 = """
            {
              "items": [
                { "videoRenderer": { "videoId": "vid123", "title": { "runs": [{ "text": "Old Dup" }] } } },
                { "videoRenderer": { "videoId": "vid456", "title": { "runs": [{ "text": "Page 2 Video" }] } } }
              ]
            }
            """;
        (List<OnlineVideoSearchResult> p2, string? p2Token) = OnlineVideoResolver.ParseYouTubeSearchPageJson(page2, seen);
        Assert.Single(p2);
        Assert.Equal("https://www.youtube.com/watch?v=vid456", p2[0].Url);
        Assert.Null(p2Token);

        (List<OnlineVideoSearchResult> bad, string? badToken) = OnlineVideoResolver.ParseYouTubeSearchPageJson("not json");
        Assert.Empty(bad);
        Assert.Null(badToken);
    }

    [Fact]
    public void SanitizeTitle_FlattensUnicodeFancyFontsAndFormatChars()
    {
        Assert.Equal("lilslowgod.", OnlineVideoResolver.SanitizeTitle("𝖑𝖎𝖑𝖘𝖑𝖔𝖜𝖌𝖔𝖉."));
        Assert.Equal("4K Tokyo 雨", OnlineVideoResolver.SanitizeTitle("４Ｋ\u3000Ｔｏｋｙｏ\u200E 雨"));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-5, null)]
    [InlineData(1, "1 view")]
    [InlineData(850, "850 views")]
    [InlineData(146658, "146.7K views")]
    [InlineData(44538097, "44.5M views")]
    [InlineData(2000000000, "2B views")]
    public void FormatViewCount_FormatsCompactLabels(long count, string? expected)
    {
        Assert.Equal(expected, OnlineVideoResolver.FormatViewCount(count));
    }

    [Fact]
    public void FormatRelativeAge_FormatsExpectedUnitsAndRejectsInvalid()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("Just now", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddSeconds(-30)).ToUnixTimeSeconds(), now));
        Assert.Equal("15 minutes ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddMinutes(-15)).ToUnixTimeSeconds(), now));
        Assert.Equal("1 hour ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddHours(-1)).ToUnixTimeSeconds(), now));
        Assert.Equal("5 days ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddDays(-5)).ToUnixTimeSeconds(), now));
        Assert.Equal("3 months ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddDays(-95)).ToUnixTimeSeconds(), now));
        Assert.Equal("1 year ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddDays(-400)).ToUnixTimeSeconds(), now));
        Assert.Equal("16 years ago", OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(new DateTime(2010, 12, 19, 0, 0, 0, DateTimeKind.Utc)).ToUnixTimeSeconds(), now));
        Assert.Null(OnlineVideoResolver.FormatRelativeAge(0, now));
        Assert.Null(OnlineVideoResolver.FormatRelativeAge(new DateTimeOffset(now.AddDays(2)).ToUnixTimeSeconds(), now));
    }

    [Fact]
    public void ParseSuggestionsJson_CleansDedupesCapsAndRejectsInvalid()
    {
        const string json = """
            ["tokyo rain", ["tokyo rain", "  TOKYO\u3000RAIN ", "４Ｋ tokyo", "tokyo lofi", "tokyo cafe", "tokyo night", "tokyo walk", "extra item"]]
            """;

        IReadOnlyList<string> results = OnlineVideoResolver.ParseSuggestionsJson(json, maxResults: 6);
        Assert.Equal(6, results.Count);
        Assert.Equal("tokyo rain", results[0]);
        Assert.Equal("4K tokyo", results[1]);
        Assert.Equal("tokyo walk", results[5]);

        Assert.Empty(OnlineVideoResolver.ParseSuggestionsJson("not json"));
        Assert.Empty(OnlineVideoResolver.ParseSuggestionsJson("[\"only query\"]"));
    }

    [Fact]
    public void ParseYouTubeMusicAndSoundCloudSuggestions_CleanDedupeCapAndRejectInvalid()
    {
        const string ytmJson = """
            {
              "contents": [
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "cold" }, { "text": "play" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "  COLDPLAY " }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "coldplay paradise" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "coldplay yellow" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "coldplay live" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "coldplay songs" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "coldplay clocks" }] } } },
                { "searchSuggestionRenderer": { "suggestion": { "runs": [{ "text": "extra item" }] } } }
              ]
            }
            """;

        IReadOnlyList<string> ytm = OnlineVideoResolver.ParseYouTubeMusicSuggestionsJson(ytmJson, maxResults: 6);
        Assert.Equal(["coldplay", "coldplay paradise", "coldplay yellow", "coldplay live", "coldplay songs", "coldplay clocks"], ytm);
        Assert.Empty(OnlineVideoResolver.ParseYouTubeMusicSuggestionsJson("not json"));

        const string scJson = """
            {
              "collection": [
                { "output": "coldplay" },
                { "output": "  COLDPLAY " },
                { "query": "coldplay songs" },
                { "output": "coldplay remix" }
              ]
            }
            """;

        IReadOnlyList<string> sc = OnlineVideoResolver.ParseSoundCloudSuggestionsJson(scJson, maxResults: 6);
        Assert.Equal(["coldplay", "coldplay songs", "coldplay remix"], sc);
        Assert.Empty(OnlineVideoResolver.ParseSoundCloudSuggestionsJson("{}"));
    }

    [Fact]
    public void ParseTwitchAndKickSuggestions_CleanDedupeCapAndRejectInvalid()
    {
        const string twitchJson = """
            {
              "data": {
                "searchSuggestions": {
                  "edges": [
                    { "node": { "text": "shroud" } },
                    { "node": { "text": "  SHROUD " } },
                    { "node": { "text": "imnot_shroud" } },
                    { "node": null }
                  ]
                }
              }
            }
            """;

        Assert.Equal(["shroud", "imnot_shroud"], OnlineVideoResolver.ParseTwitchSuggestionsJson(twitchJson, maxResults: 6));
        Assert.Empty(OnlineVideoResolver.ParseTwitchSuggestionsJson("not json"));

        const string kickJson = """
            {
              "channels": [
                { "slug": "xqc" },
                { "slug": "  XQC " },
                { "slug": "xqcisoffline" },
                { "slug": "xqc247" },
                null
              ]
            }
            """;

        Assert.Equal(["xqc", "xqcisoffline", "xqc247"], OnlineVideoResolver.ParseKickSuggestionsJson(kickJson, maxResults: 6));
        Assert.Empty(OnlineVideoResolver.ParseKickSuggestionsJson("{}"));
    }

    [Fact]
    public void BuildSearchStartInfo_And_ParseSearchResultLine_SupportTwitchAndKick()
    {
        Assert.Equal("shroud", OnlineVideoResolver.NormalizeChannelName("  @shroud  "));
        Assert.Equal(string.Empty, OnlineVideoResolver.NormalizeChannelName("two words"));

        ProcessStartInfo twitchPsi = OnlineVideoResolver.BuildSearchStartInfo(
            "@Shroud",
            fetchCount: 80,
            streamJsonLines: true,
            source: OnlineVideoSearchSource.Twitch);
        Assert.Contains("--dump-json", twitchPsi.ArgumentList);
        Assert.Contains("--playlist-end", twitchPsi.ArgumentList);
        Assert.Equal("https://www.twitch.tv/shroud/videos", twitchPsi.ArgumentList[^1]);

        ProcessStartInfo kickLivePsi = OnlineVideoResolver.BuildChannelLiveCheckStartInfo("@xQc", OnlineVideoSearchSource.Kick);
        Assert.Contains("--skip-download", kickLivePsi.ArgumentList);
        Assert.Equal("https://kick.com/xqc", kickLivePsi.ArgumentList[^1]);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Twitch flat VOD uses url_transparent, playlist_id fallback for channel, and keeps static-cdn thumbnail.
        OnlineVideoSearchResult? twitchVod = OnlineVideoResolver.ParseSearchResultLine(
            """{"_type":"url_transparent","ie_key":"TwitchVod","id":"v2962393040","url":"https://www.twitch.tv/videos/2962393040","title":"FPS Mode","thumbnail":"https://static-cdn.jtvnw.net/cf_vods/t.jpg","duration":3661,"view_count":1720,"playlist_id":"shroud"}""",
            seen,
            OnlineVideoSearchSource.Twitch);
        Assert.NotNull(twitchVod);
        Assert.Equal("https://www.twitch.tv/videos/2962393040", twitchVod.Url);
        Assert.Equal("https://static-cdn.jtvnw.net/cf_vods/t.jpg", twitchVod.ThumbnailUrl);
        Assert.Equal("shroud", twitchVod.Channel);

        // Kick flat VOD strips #__youtubedl_smuggle fragment and does not invent a YouTube thumbnail.
        OnlineVideoSearchResult? kickVod = OnlineVideoResolver.ParseSearchResultLine(
            """{"_type":"url_transparent","ie_key":"KickVOD","id":"01a2860c","url":"https://kick.com/xqc/videos/01a2860c#__youtubedl_smuggle=%7B%22availability%22%3A+%22public%22%7D","title":"Late Night","duration":600,"channel":"xQc"}""",
            seen,
            OnlineVideoSearchSource.Kick);
        Assert.NotNull(kickVod);
        Assert.Equal("https://kick.com/xqc/videos/01a2860c", kickVod.Url);
        Assert.Equal("xQc", kickVod.Channel);
        Assert.Null(kickVod.ThumbnailUrl);

        // Live check normalizes canonical channel URL and forces IsLive with null duration.
        OnlineVideoSearchResult? live = OnlineVideoResolver.ParseLiveCheckLine(
            """{"_type":"video","ie_key":"KickLive","id":"123","url":"https://kick.com/xqc/live","title":"LIVE NOW","channel":"xQc","is_live":true,"duration":123}""",
            "xqc",
            OnlineVideoSearchSource.Kick);
        Assert.NotNull(live);
        Assert.Equal("https://kick.com/xqc", live.Url);
        Assert.True(live.IsLive);
        Assert.Null(live.Duration);

        // Live HLS manifests from Twitch and Kick contain "/v1/playlist/" and must not be filtered as YouTube playlists.
        OnlineVideoSearchResult? twitchLive = OnlineVideoResolver.ParseLiveCheckLine(
            """{"_type":"video","extractor":"twitch:stream","id":"321737799132","url":"https://aps32.playlist.ttvnw.net/v1/playlist/abc.m3u8","webpage_url":"https://www.twitch.tv/halifax","title":"Halifax (live)","uploader":"Halifax","is_live":true,"live_status":"is_live"}""",
            "Halifax",
            OnlineVideoSearchSource.Twitch);
        Assert.NotNull(twitchLive);
        Assert.Equal("https://www.twitch.tv/halifax", twitchLive.Url);
        Assert.Equal("Halifax", twitchLive.Channel);
        Assert.True(twitchLive.IsLive);

        OnlineVideoSearchResult? kickLive = OnlineVideoResolver.ParseLiveCheckLine(
            """{"_type":"video","extractor":"kick:live","id":"144643279","url":"https://fa723fc1b171.aps32.playlist.live-video.net/v1/playlist/xyz.m3u8","webpage_url":"https://kick.com/binks69","title":"Valo done","channel":"Binks69","is_live":true,"live_status":"is_live"}""",
            "binks69",
            OnlineVideoSearchSource.Kick);
        Assert.NotNull(kickLive);
        Assert.Equal("https://kick.com/binks69", kickLive.Url);
        Assert.Equal("Binks69", kickLive.Channel);
        Assert.True(kickLive.IsLive);
    }

    [Fact]
    public void ParseSoundCloudApiResultsJson_FiltersSnipPreviewsAndMapsFields()
    {
        string json = """
            {
              "collection": [
                {
                  "id": 2342190206,
                  "title": "Wild & Blue",
                  "policy": "SNIP",
                  "duration": 30000,
                  "full_duration": 177000,
                  "playback_count": 79,
                  "user": { "username": "WaylonJennings", "avatar_url": "https://i1.sndcdn.com/avatars-abc-large.jpg" }
                },
                {
                  "id": 111222333,
                  "title": "Short Interlude",
                  "policy": "ALLOW",
                  "duration": 22000,
                  "full_duration": 22000,
                  "playback_count": 420,
                  "artwork_url": null,
                  "user": { "username": "Artist", "avatar_url": "https://i1.sndcdn.com/avatars-xyz-large.jpg" }
                },
                {
                  "id": 1194460366,
                  "title": "Wild Blue",
                  "policy": "ALLOW",
                  "duration": 256700,
                  "full_duration": 256700,
                  "playback_count": 35478,
                  "artwork_url": "https://i1.sndcdn.com/artworks-abc-large.jpg",
                  "user": { "username": "John Mayer" }
                }
              ]
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> results = OnlineVideoResolver.ParseSoundCloudApiResultsJson(json);

        Assert.Equal(2, results.Count);
        Assert.Equal("https://api.soundcloud.com/tracks/111222333", results[0].Url);
        Assert.Equal("https://i1.sndcdn.com/avatars-xyz-t500x500.jpg", results[0].ThumbnailUrl);
        Assert.True(results[0].IsAudioOnly);

        Assert.Equal("https://api.soundcloud.com/tracks/1194460366", results[1].Url);
        Assert.Equal("Wild Blue", results[1].Title);
        Assert.Equal("John Mayer", results[1].Channel);
        Assert.Equal("https://i1.sndcdn.com/artworks-abc-t500x500.jpg", results[1].ThumbnailUrl);
        Assert.Equal("4:17", results[1].Duration);
        Assert.True(results[1].IsAudioOnly);
        Assert.False(results[1].IsLive);
    }

    [Fact]
    public void ParseBandcampApiResultsJson_FiltersNonTracksAndBuildsArtworkUrl()
    {
        string json = """
            {
              "auto": {
                "results": [
                  { "type": "b", "name": "C418", "item_url_root": "https://c418.bandcamp.com" },
                  { "type": "a", "name": "one", "art_id": 1911559443, "item_url_path": "https://c418.bandcamp.com/album/one" },
                  { "type": "t", "name": "stranger_think", "band_name": "C418", "art_id": 2851259844, "item_url_path": "https://c418.bandcamp.com/track/stranger-think", "img": "https://f4.bcbits.com/img/2851259844_3.jpg" },
                  { "type": "t", "name": "stranger_think dup", "band_name": "C418", "art_id": 2851259844, "item_url_path": "https://c418.bandcamp.com/track/stranger-think" },
                  { "type": "t", "name": "bad url", "band_name": "X", "item_url_path": "not-a-url" },
                  { "type": "t", "name": "Fallback Art", "band_name": "Indie", "art_id": null, "item_url_path": "https://indie.bandcamp.com/track/fallback", "img": "https://f4.bcbits.com/img/a12345_3.jpg" }
                ]
              }
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> results = OnlineVideoResolver.ParseBandcampApiResultsJson(json);

        Assert.Equal(2, results.Count);
        Assert.Equal("https://c418.bandcamp.com/track/stranger-think", results[0].Url);
        Assert.Equal("stranger_think", results[0].Title);
        Assert.Equal("C418", results[0].Channel);
        Assert.Equal("https://f4.bcbits.com/img/a2851259844_2.jpg", results[0].ThumbnailUrl);
        Assert.True(results[0].IsAudioOnly);
        Assert.False(results[0].IsLive);

        Assert.Equal("https://indie.bandcamp.com/track/fallback", results[1].Url);
        Assert.Equal("https://f4.bcbits.com/img/a12345_3.jpg", results[1].ThumbnailUrl);
        Assert.True(results[1].IsAudioOnly);
    }

    [Fact]
    public void ParsePodcastsSearchJson_ParsesEpisodesAndFiltersInvalidItems()
    {
        string json = """
            {
              "resultCount": 5,
              "results": [
                {
                  "wrapperType": "podcastEpisode",
                  "collectionId": 1537788786,
                  "trackName": "275 - Example Episode",
                  "collectionName": "Example Show",
                  "artistName": "Fallback Host",
                  "episodeUrl": "https://cdn.example.com/audio/ep275.mp3?token=abc",
                  "artworkUrl600": "https://is5-ssl.mzstatic.com/art/600x600bb.jpg",
                  "artworkUrl100": "https://is5-ssl.mzstatic.com/art/100x100bb.jpg",
                  "trackTimeMillis": 3017000,
                  "releaseDate": "2026-12-01T12:00:00Z"
                },
                {
                  "wrapperType": "podcastEpisode",
                  "trackName": "Duplicate Episode",
                  "episodeUrl": "https://cdn.example.com/audio/ep275.mp3?token=abc"
                },
                {
                  "wrapperType": "track",
                  "collectionName": "Show Without Episode URL"
                },
                {
                  "wrapperType": "podcastEpisode",
                  "trackName": "Bad URL",
                  "episodeUrl": "ftp://cdn.example.com/ep.mp3"
                },
                {
                  "wrapperType": "podcastEpisode",
                  "trackName": "Long Episode",
                  "artistName": "Indie Host",
                  "episodeUrl": "https://cdn.example.com/audio/ep276.m4a",
                  "artworkUrl100": "https://is5-ssl.mzstatic.com/art/100x100bb.jpg",
                  "trackTimeMillis": 3723000
                }
              ]
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> results = OnlineVideoResolver.ParsePodcastsSearchJson(json);

        Assert.Equal(2, results.Count);
        Assert.Equal("https://cdn.example.com/audio/ep275.mp3?token=abc", results[0].Url);
        Assert.Equal("275 - Example Episode", results[0].Title);
        Assert.Equal("Example Show", results[0].Channel);
        Assert.Equal("https://is5-ssl.mzstatic.com/art/600x600bb.jpg", results[0].ThumbnailUrl);
        Assert.Equal("50:17", results[0].Duration);
        Assert.NotNull(results[0].UploadedAgo);
        Assert.True(results[0].IsAudioOnly);
        Assert.False(results[0].IsLive);
        Assert.Equal(1537788786, results[0].PodcastCollectionId);

        Assert.Equal("https://cdn.example.com/audio/ep276.m4a", results[1].Url);
        Assert.Equal("Indie Host", results[1].Channel);
        Assert.Equal("https://is5-ssl.mzstatic.com/art/100x100bb.jpg", results[1].ThumbnailUrl);
        Assert.Equal("1:02:03", results[1].Duration);
        Assert.True(results[1].IsAudioOnly);
        Assert.Null(results[1].PodcastCollectionId);

        Assert.Empty(OnlineVideoResolver.ParsePodcastsSearchJson("{bad json"));
    }

    [Fact]
    public async Task GetSuggestionsAsync_Podcasts_ReturnsEmpty()
    {
        IReadOnlyList<string> suggestions = await OnlineVideoResolver.GetSuggestionsAsync("huberman", OnlineVideoSearchSource.Podcasts);
        Assert.Empty(suggestions);
    }

    [Theory]
    [InlineData("https://podcasts.apple.com/in/podcast/the-rest-is-history/id1537788786", true, 1537788786L, null)]
    [InlineData("https://podcasts.apple.com/us/podcast/show/id1537788786?uo=4&i=1000600017070", true, 1537788786L, 1000600017070L)]
    [InlineData("https://www.podcasts.apple.com/us/podcast/id1537788786", true, 1537788786L, null)]
    [InlineData("podcasts.apple.com/in/podcast/show/id6785840595", true, 6785840595L, null)]
    [InlineData("https://podcasts.apple.com/in/artist/someone/id123456", false, 0L, null)]
    [InlineData("https://podcasts.apple.com/in/channel/some-channel/id123456", false, 0L, null)]
    [InlineData("https://example.com/podcast/id1537788786", false, 0L, null)]
    [InlineData("https://podcasts.apple.com/us/browse", false, 0L, null)]
    public void TryParseApplePodcastsUrl_ParsesShowAndEpisodeIds(string input, bool expectedValid, long expectedShowId, long? expectedEpisodeId)
    {
        bool normalized = OnlineVideoResolver.TryNormalizeInputUrl(input, out string url);
        Assert.True(normalized);
        bool ok = OnlineVideoResolver.TryParseApplePodcastsUrl(url, out long showId, out long? episodeId);
        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedShowId, showId);
        Assert.Equal(expectedEpisodeId, episodeId);
    }

    [Fact]
    public void ParsePodcastsSearchJson_ShowsOnly_ParsesShowCardsAndPseudoUrl()
    {
        string json = """
            {
              "results": [
                {
                  "wrapperType": "track",
                  "kind": "podcast",
                  "collectionId": 1605187815,
                  "collectionName": "Let's Talk Religion",
                  "artistName": "Filip Holm",
                  "artworkUrl600": "https://is5-ssl.mzstatic.com/art/600x600bb.jpg",
                  "trackCount": 194
                },
                {
                  "wrapperType": "track",
                  "collectionId": 1605187815,
                  "collectionName": "Duplicate"
                }
              ]
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> shows = OnlineVideoResolver.ParsePodcastsSearchJson(json, showsOnly: true);
        OnlineVideoSearchResult show = Assert.Single(shows);
        Assert.Equal("https://podcasts.apple.com/podcast/id1605187815", show.Url);
        Assert.Equal("Let's Talk Religion", show.Title);
        Assert.Equal("194 eps", show.ViewCount);
        Assert.Equal("Filip Holm", show.UploadedAgo);
        Assert.Equal(1605187815, show.PodcastCollectionId);
        Assert.True(show.IsAudioOnly);
    }

    [Fact]
    public void ParseKickClipsJson_ParsesClipsAndFiltersInvalid()
    {
        string json = """
            {
              "clips": [
                {
                  "title": "Wild Moment",
                  "clip_url": "https://clips.kick.com/clips/dh/abc/playlist.m3u8",
                  "thumbnail_url": "https://clips.kick.com/clips/dh/abc/thumbnail.png",
                  "duration": 30,
                  "views": 359497,
                  "created_at": "2026-12-01T00:00:00Z"
                },
                { "title": "Bad", "clip_url": "not-a-url" }
              ]
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> clips = OnlineVideoResolver.ParseKickClipsJson(json, "xqc");
        OnlineVideoSearchResult clip = Assert.Single(clips);
        Assert.Equal("https://clips.kick.com/clips/dh/abc/playlist.m3u8", clip.Url);
        Assert.Equal("Wild Moment", clip.Title);
        Assert.Equal("0:30", clip.Duration);
        Assert.Equal("xqc", clip.Channel);
        Assert.False(clip.IsLive);
    }

    [Fact]
    public void BilibiliParseLiveSearchJson_ParsesLiveRooms()
    {
        string json = """
            {
              "code": 0,
              "data": {
                "result": {
                  "live_room": [
                    {
                      "roomid": 1823457060,
                      "title": "<em>Music</em> Live",
                      "uname": "HostA",
                      "cover": "//i0.hdslb.com/bfs/live/cover.jpg",
                      "online": 1200
                    }
                  ]
                }
              }
            }
            """;

        var rooms = BilibiliSearchClient.ParseLiveSearchJson(json, out int code);
        Assert.Equal(0, code);
        OnlineVideoSearchResult room = Assert.Single(rooms);
        Assert.Equal("https://live.bilibili.com/1823457060", room.Url);
        Assert.Equal("Music Live", room.Title);
        Assert.Equal("HostA", room.Channel);
        Assert.Equal("https://i0.hdslb.com/bfs/live/cover.jpg", room.ThumbnailUrl);
        Assert.True(room.IsLive);
    }

    [Fact]
    public void YouTubeMusic_InnerTubeSearchAndArtworkAndForceAudioOnly_Work()
    {
        string searchJson = """
            {
              "contents": {
                "tabbedSearchResultsRenderer": {
                  "items": [
                    {
                      "musicResponsiveListItemRenderer": {
                        "playlistItemData": { "videoId": "Q0TEUMPIhk8" },
                        "flexColumns": [
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Paradise" }] } } },
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [
                            { "text": "Coldplay" },
                            { "text": " & " },
                            { "text": "Rihanna" },
                            { "text": " • " },
                            { "text": "Mylo Xyloto" },
                            { "text": " • " },
                            { "text": "4:39" }
                          ] } } },
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "2.6B plays" }] } } }
                        ],
                        "thumbnail": {
                          "musicThumbnailRenderer": {
                            "thumbnail": {
                              "thumbnails": [
                                { "url": "https://yt3.googleusercontent.com/abc=w60-h60-l90-rj", "width": 60, "height": 60 },
                                { "url": "https://yt3.googleusercontent.com/abc=w120-h120-l90-rj", "width": 120, "height": 120 },
                                { "url": "https://i.ytimg.com/vi/Q0TEUMPIhk8/hqdefault.jpg", "width": 480, "height": 360 }
                              ]
                            }
                          }
                        }
                      }
                    },
                    {
                      "musicResponsiveListItemRenderer": {
                        "playlistItemData": { "videoId": "Q0TEUMPIhk8" },
                        "flexColumns": [
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Duplicate" }] } } }
                        ]
                      }
                    },
                    {
                      "musicResponsiveListItemRenderer": {
                        "playlistItemData": { "videoId": "bad/id" },
                        "flexColumns": [
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Bad Id" }] } } }
                        ]
                      }
                    },
                    {
                      "musicResponsiveListItemRenderer": {
                        "playlistItemData": { "videoId": "NO_ART_1" },
                        "flexColumns": [
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "No Art" }] } } },
                          { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "3:12" }] } } }
                        ],
                        "thumbnail": null
                      }
                    }
                  ]
                }
              }
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> results = OnlineVideoResolver.ParseYouTubeMusicSearchJson(searchJson);
        Assert.Equal(2, results.Count);
        OnlineVideoSearchResult track = results[0];
        Assert.Equal("https://music.youtube.com/watch?v=Q0TEUMPIhk8", track.Url);
        Assert.Equal("Paradise", track.Title);
        Assert.Equal("Coldplay & Rihanna", track.Channel);
        Assert.Equal("4:39", track.Duration);
        Assert.Equal("2.6B views", track.ViewCount);
        Assert.Equal("https://yt3.googleusercontent.com/abc=w544-h544-l90-rj", track.ThumbnailUrl);
        Assert.True(track.IsAudioOnly);
        Assert.Null(results[1].Channel);
        Assert.Equal("3:12", results[1].Duration);
        Assert.Null(results[1].ThumbnailUrl);

        string nextJson = """
            {
              "contents": {
                "playlistPanelVideoRenderer": {
                  "videoId": "Q0TEUMPIhk8",
                  "thumbnail": {
                    "thumbnails": [
                      { "url": "https://yt3.googleusercontent.com/abc=w120-h120-l90-rj", "width": 120, "height": 120 },
                      { "url": "https://yt3.googleusercontent.com/abc=w544-h544-l90-rj", "width": 544, "height": 544 }
                    ]
                  }
                }
              }
            }
            """;
        Assert.Equal(
            "https://yt3.googleusercontent.com/abc=w544-h544-l90-rj",
            OnlineVideoResolver.ParseYouTubeMusicNextArtworkUrl(nextJson, "Q0TEUMPIhk8"));
        Assert.Null(OnlineVideoResolver.ParseYouTubeMusicNextArtworkUrl(nextJson, "OTHER"));

        string watchJson = """
            {
              "extractor": "youtube",
              "webpage_url": "https://www.youtube.com/watch?v=duUG_sS6h4c",
              "title": "Wild Blue",
              "artist": "John Mayer",
              "channel": "John Mayer - Topic",
              "duration": 252,
              "formats": [
                { "format_id": "18", "url": "https://example.com/video.mp4", "ext": "mp4", "vcodec": "avc1.42001E", "acodec": "mp4a.40.2", "width": 640, "height": 360, "protocol": "https" },
                { "format_id": "140", "url": "https://example.com/audio.m4a", "ext": "m4a", "vcodec": "none", "acodec": "mp4a.40.2", "abr": 129.5, "protocol": "https" },
                { "format_id": "251", "url": "https://example.com/audio.webm", "ext": "webm", "vcodec": "none", "acodec": "opus", "abr": 138.0, "protocol": "https" }
              ]
            }
            """;

        OnlineVideoResolution? audioOnly = OnlineVideoResolver.ParseYtDlpJson(watchJson, "music.youtube.com", forceAudioOnly: true);
        Assert.NotNull(audioOnly);
        Assert.True(audioOnly!.IsAudioOnly);
        Assert.Equal("John Mayer", audioOnly.Channel);
        Assert.Equal("https://example.com/audio.m4a", audioOnly.StreamUrl);
        Assert.Empty(audioOnly.Qualities ?? []);
    }

    [Fact]
    public void ParseYtDlpJson_SoundCloud_PicksBestAudioAndDetectsPreview()
    {
        string fullJson = """
            {
              "extractor": "soundcloud",
              "webpage_url": "https://soundcloud.com/artist/wild-blue",
              "title": "Wild Blue",
              "uploader": "John Mayer",
              "duration": 256.7,
              "thumbnail": "https://i1.sndcdn.com/art-original.jpg",
              "formats": [
                { "format_id": "hls_aac_96k", "url": "https://cf-hls.sndcdn.com/96.m3u8", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "m3u8_native", "abr": 96 },
                { "format_id": "hls_aac_160k", "url": "https://cf-hls.sndcdn.com/160.m3u8", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "m3u8_native", "abr": 160 }
              ]
            }
            """;
        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(fullJson, "fallback");
        Assert.NotNull(resolved);
        Assert.True(resolved.IsAudioOnly);
        Assert.False(resolved.IsPreview);
        Assert.Equal("https://cf-hls.sndcdn.com/160.m3u8", resolved.StreamUrl);
        Assert.Equal(160, resolved.AudioBitrateKbps);
        Assert.Empty(resolved.Qualities ?? []);

        string previewJson = """
            {
              "extractor": "soundcloud",
              "webpage_url": "https://soundcloud.com/artist/anti-hero",
              "title": "Anti-Hero",
              "uploader": "Taylor Swift",
              "duration": 30.0,
              "formats": [
                { "format_id": "hls_mp3_1_0_preview", "url": "https://cf-hls.sndcdn.com/p.m3u8", "vcodec": "none", "acodec": "mp3", "ext": "mp3", "protocol": "m3u8_native", "abr": 128 }
              ]
            }
            """;
        OnlineVideoResolution? preview = OnlineVideoResolver.ParseYtDlpJson(previewJson, "fallback");
        Assert.NotNull(preview);
        Assert.True(preview.IsAudioOnly);
        Assert.True(preview.IsPreview);
    }

    [Fact]
    public void ParseYtDlpJson_Bandcamp_ResolvesAudioOnlyAndSkipsShortTrackPreviewFlag()
    {
        string json = """
            {
              "extractor": "Bandcamp",
              "webpage_url": "https://c418.bandcamp.com/track/intro",
              "title": "Intro",
              "uploader": "C418",
              "duration": 25.0,
              "thumbnail": "https://f4.bcbits.com/img/a3390257927_5.jpg",
              "formats": [
                { "format_id": "mp3-128", "url": "https://t4.bcbits.com/stream/abc/mp3-128/1", "vcodec": "none", "acodec": "mp3", "ext": "mp3", "protocol": "https", "abr": 128 }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(json, "fallback");
        Assert.NotNull(resolved);
        Assert.True(resolved.IsAudioOnly);
        Assert.False(resolved.IsPreview);
        Assert.Equal("mp3", resolved.AudioCodec);
        Assert.Equal(128, resolved.AudioBitrateKbps);
        Assert.Equal("https://f4.bcbits.com/img/a3390257927_5.jpg", resolved.ThumbnailUrl);
        Assert.Empty(resolved.Qualities ?? []);

        string albumJson = """
            {
              "_type": "playlist",
              "title": "Thought Texture",
              "entries": [
                {
                  "extractor": "Bandcamp",
                  "webpage_url": "https://ctatsu.bandcamp.com/track/breathing-again",
                  "title": "Opaline - Breathing Again",
                  "uploader": "Opaline",
                  "duration": 230.1,
                  "thumbnail": "https://f4.bcbits.com/img/a2422764825_5.jpg",
                  "formats": [
                    { "format_id": "mp3-128", "url": "https://t4.bcbits.com/stream/xyz/mp3-128/1", "vcodec": "none", "acodec": "mp3", "ext": "mp3", "protocol": "https", "abr": 128 }
                  ]
                }
              ]
            }
            """;

        OnlineVideoResolution? albumTrack = OnlineVideoResolver.ParseYtDlpJson(albumJson, "fallback");
        Assert.NotNull(albumTrack);
        Assert.True(albumTrack.IsAudioOnly);
        Assert.Equal("Opaline - Breathing Again", albumTrack.Title);
        Assert.Equal("https://t4.bcbits.com/stream/xyz/mp3-128/1", albumTrack.StreamUrl);
    }

    [Fact]
    public void ParseYtDlpJson_GenericAudioOnlyAndNestedPlaylist_ResolvesFirstTrack()
    {
        string nestedMixcloudJson = """
            {
              "_type": "playlist",
              "entries": [
                {
                  "_type": "playlist",
                  "entries": [
                    {
                      "extractor": "mixcloud",
                      "webpage_url": "https://www.mixcloud.com/dj/chill-set/",
                      "title": "Chill Set",
                      "uploader": "DJ Example",
                      "duration": 3600,
                      "formats": [
                        { "format_id": "audio-aac", "url": "https://stream.mixcloud.com/chill.m4a", "vcodec": "none", "acodec": "mp4a.40.2", "ext": "m4a", "protocol": "https", "abr": 128 }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        OnlineVideoResolution? resolved = OnlineVideoResolver.ParseYtDlpJson(nestedMixcloudJson, "fallback");
        Assert.NotNull(resolved);
        Assert.True(resolved.IsAudioOnly);
        Assert.False(resolved.IsPreview);
        Assert.Equal("Chill Set", resolved.Title);
        Assert.Equal("https://stream.mixcloud.com/chill.m4a", resolved.StreamUrl);
    }

    [Theory]
    [InlineData("https://cdn.example.com/song.mp3", true)]
    [InlineData("https://cdn.example.com/track.m4a?token=1", true)]
    [InlineData("https://cdn.example.com/clip.ogg", true)]
    [InlineData("https://cdn.example.com/video.mp4", true)]
    [InlineData("https://cdn.example.com/page.html", false)]
    public void IsDirectMediaUrl_AcceptsDirectAudioAndVideo(string url, bool expected)
    {
        Assert.Equal(expected, OnlineVideoResolver.IsDirectMediaUrl(url));
    }

    [Fact]
    public void FormatOnlineVideoInfo_AudioOnly_ReturnsAudioFields()
    {
        var resolution = new OnlineVideoResolution(
            "https://cf-hls.sndcdn.com/160.m3u8",
            "Wild Blue",
            IsDirect: false,
            AudioCodec: "mp4a.40.2",
            AudioBitrateKbps: 160,
            IsAudioOnly: true);

        OnlineVideoInfo info = OnlineVideoResolver.FormatOnlineVideoInfo(
            resolution, 0, 0, 0, isActive: true, isPaused: false, isBuffering: false, 1.0, isLive: false);

        Assert.Equal("—", info.Resolution);
        Assert.Equal("AAC", info.Codecs);
        Assert.Equal("160 kbps", info.Bitrate);
        Assert.Equal("Playing · 100%", info.Buffer);
        Assert.Equal("—", info.Range);
    }

    [Fact]
    public void ParseYouTubeSearchPageJson_PlaylistsAndChannels_ReturnContainerItems()
    {
        string playlistJson = """
            {
              "contents": {
                "lockupViewModel": {
                  "contentId": "PLF3eNE6vR-4WsBf8qnJLqBywqX39QczxJ",
                  "contentType": "LOCKUP_CONTENT_TYPE_PLAYLIST",
                  "contentImage": {
                    "collectionThumbnailViewModel": {
                      "primaryThumbnail": {
                        "thumbnailViewModel": {
                          "image": {
                            "sources": [
                              { "url": "https://i.ytimg.com/vi/abc/hq720.jpg", "width": 720, "height": 404 }
                            ]
                          },
                          "overlays": [
                            { "thumbnailBadgeViewModel": { "text": "75 videos", "badgeStyle": "THUMBNAIL_OVERLAY_BADGE_STYLE_DEFAULT" } }
                          ]
                        }
                      }
                    }
                  },
                  "metadata": {
                    "lockupMetadataViewModel": {
                      "title": { "content": "1 Hour of Lofi Hip Hop" },
                      "metadata": {
                        "contentMetadataViewModel": {
                          "metadataRows": [
                            { "metadataParts": [ { "text": { "content": "the bootleg boy 2" } }, { "text": { "content": "Playlist" } } ] }
                          ]
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        (List<OnlineVideoSearchResult> playlists, _) = OnlineVideoResolver.ParseYouTubeSearchPageJson(playlistJson, filter: OnlineVideoSearchFilter.Playlists);
        OnlineVideoSearchResult pl = Assert.Single(playlists);
        Assert.True(pl.IsContainer);
        Assert.False(pl.IsAudioOnly);
        Assert.Equal("https://www.youtube.com/playlist?list=PLF3eNE6vR-4WsBf8qnJLqBywqX39QczxJ", pl.Url);
        Assert.Equal("1 Hour of Lofi Hip Hop", pl.Title);
        Assert.Equal("the bootleg boy 2", pl.Channel);
        Assert.Equal("75 videos", pl.ViewCount);
        Assert.Equal("https://i.ytimg.com/vi/abc/hq720.jpg", pl.ThumbnailUrl);

        string channelJson = """
            {
              "contents": {
                "channelRenderer": {
                  "channelId": "UCEn3fRj2e0mpqYsijxnzayg",
                  "title": { "simpleText": "Xyla Foxlin" },
                  "subscriberCountText": { "simpleText": "@xylafoxlin" },
                  "videoCountText": { "simpleText": "713K subscribers" },
                  "thumbnail": {
                    "thumbnails": [
                      { "url": "//yt3.googleusercontent.com/avatar=s88", "width": 88, "height": 88 },
                      { "url": "//yt3.googleusercontent.com/avatar=s176", "width": 176, "height": 176 }
                    ]
                  }
                }
              }
            }
            """;

        (List<OnlineVideoSearchResult> channels, _) = OnlineVideoResolver.ParseYouTubeSearchPageJson(channelJson, filter: OnlineVideoSearchFilter.Channels);
        OnlineVideoSearchResult ch = Assert.Single(channels);
        Assert.True(ch.IsContainer);
        Assert.Equal("https://www.youtube.com/channel/UCEn3fRj2e0mpqYsijxnzayg", ch.Url);
        Assert.Equal("Xyla Foxlin", ch.Title);
        Assert.Equal("@xylafoxlin", ch.Channel);
        Assert.Equal("713K subscribers", ch.ViewCount);
        Assert.Equal("https://yt3.googleusercontent.com/avatar=s176", ch.ThumbnailUrl);
    }

    [Fact]
    public void ParseYouTubeBrowseJson_ParsesLockupVideosWithHeaderChannelFallback()
    {
        string browseJson = """
            {
              "header": {
                "pageHeaderViewModel": {
                  "title": { "dynamicTextViewModel": { "text": { "content": "Xyla Foxlin" } } }
                }
              },
              "contents": {
                "lockupViewModel": {
                  "contentId": "WMvZFxvy3ko",
                  "contentType": "LOCKUP_CONTENT_TYPE_VIDEO",
                  "contentImage": {
                    "thumbnailViewModel": {
                      "image": { "sources": [ { "url": "https://i.ytimg.com/vi/WMvZFxvy3ko/hq720.jpg", "width": 720, "height": 404 } ] },
                      "overlays": [ { "thumbnailBadgeViewModel": { "text": "30:18", "badgeStyle": "THUMBNAIL_OVERLAY_BADGE_STYLE_DEFAULT" } } ]
                    }
                  },
                  "metadata": {
                    "lockupMetadataViewModel": {
                      "title": { "content": "Building Wing Ribs" },
                      "metadata": {
                        "contentMetadataViewModel": {
                          "metadataRows": [
                            { "metadataParts": [ { "text": { "content": "1.1M views" } }, { "text": { "content": "12 days ago" } } ] }
                          ]
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> videos = OnlineVideoResolver.ParseYouTubeBrowseJson(browseJson);
        OnlineVideoSearchResult v = Assert.Single(videos);
        Assert.False(v.IsContainer);
        Assert.Equal("https://www.youtube.com/watch?v=WMvZFxvy3ko", v.Url);
        Assert.Equal("Building Wing Ribs", v.Title);
        Assert.Equal("Xyla Foxlin", v.Channel);
        Assert.Equal("30:18", v.Duration);
        Assert.Equal("1.1M views", v.ViewCount);
        Assert.Equal("12 days ago", v.UploadedAgo);
    }

    [Fact]
    public void ParseYouTubeMusicContainerSearchAndBrowse_ParsesNonSquareThumbsAndPodcastEpisodes()
    {
        string searchJson = """
            {
              "contents": {
                "musicResponsiveListItemRenderer": {
                  "navigationEndpoint": { "browseEndpoint": { "browseId": "VLPL123" } },
                  "thumbnail": {
                    "musicThumbnailRenderer": {
                      "thumbnail": { "thumbnails": [ { "url": "https://i.ytimg.com/vi/A7uNvvAKsYU/hq720.jpg", "width": 800, "height": 450 } ] }
                    }
                  },
                  "flexColumns": [
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Lofi Hip Hop" } ] } } },
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Mimi Lofi Chill • 139K views" } ] } } }
                  ]
                }
              }
            }
            """;

        OnlineVideoSearchResult pl = Assert.Single(OnlineVideoResolver.ParseYouTubeMusicSearchJson(searchJson, isContainerFilter: true));
        Assert.True(pl.IsContainer);
        Assert.Equal("https://music.youtube.com/browse/VLPL123", pl.Url);
        Assert.Equal("Lofi Hip Hop", pl.Title);
        Assert.Equal("Mimi Lofi Chill", pl.Channel);
        Assert.Equal("139K views", pl.ViewCount);
        Assert.Equal("https://i.ytimg.com/vi/A7uNvvAKsYU/hq720.jpg", pl.ThumbnailUrl);

        string albumBrowseJson = """
            {
              "header": {
                "musicResponsiveHeaderRenderer": {
                  "straplineTextOne": { "runs": [ { "text": "Daft Punk" } ] },
                  "thumbnail": {
                    "musicThumbnailRenderer": {
                      "thumbnail": { "thumbnails": [ { "url": "https://yt3.googleusercontent.com/ram=w544-h544-l90-rj", "width": 544, "height": 544 } ] }
                    }
                  }
                }
              },
              "contents": {
                "musicResponsiveListItemRenderer": {
                  "playlistItemData": { "videoId": "IluRBvnYMoY" },
                  "flexColumns": [
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Give Life Back to Music" } ] } } },
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Daft Punk" } ] } } },
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "56M plays" } ] } } }
                  ],
                  "fixedColumns": [
                    { "musicResponsiveListItemFixedColumnRenderer": { "text": { "runs": [ { "text": "4:36" } ] } } }
                  ]
                },
                "musicMultiRowListItemRenderer": {
                  "onTap": { "watchEndpoint": { "videoId": "NljjYWP_4g0" } },
                  "title": { "runs": [ { "text": "Ep 508" } ] },
                  "subtitle": { "runs": [ { "text": "375K views • 19h ago" } ] },
                  "playbackProgress": {
                    "musicPlaybackProgressRenderer": {
                      "playbackProgressText": { "runs": [ { "text": " • 2 hr 39 min" } ] }
                    }
                  }
                }
              }
            }
            """;

        IReadOnlyList<OnlineVideoSearchResult> browseItems = OnlineVideoResolver.ParseYouTubeMusicBrowseJson(albumBrowseJson);
        Assert.Equal(2, browseItems.Count);
        Assert.Equal("https://music.youtube.com/watch?v=IluRBvnYMoY", browseItems[0].Url);
        Assert.Equal("4:36", browseItems[0].Duration);
        Assert.Equal("56M views", browseItems[0].ViewCount);
        Assert.Equal("https://yt3.googleusercontent.com/ram=w544-h544-l90-rj", browseItems[0].ThumbnailUrl);
        Assert.Equal("https://music.youtube.com/watch?v=NljjYWP_4g0", browseItems[1].Url);
        Assert.Equal("Ep 508", browseItems[1].Title);
        Assert.Equal("Daft Punk", browseItems[1].Channel);
        Assert.Equal("2 hr 39 min", browseItems[1].Duration);
        Assert.Equal("375K views", browseItems[1].ViewCount);
        Assert.Equal("19h ago", browseItems[1].UploadedAgo);

        string nonSquareTrackSearchJson = """
            {
              "contents": {
                "musicResponsiveListItemRenderer": {
                  "playlistItemData": { "videoId": "FxzBvqY5PP0" },
                  "thumbnail": {
                    "musicThumbnailRenderer": {
                      "thumbnail": { "thumbnails": [ { "url": "https://i.ytimg.com/vi/FxzBvqY5PP0/hqdefault.jpg", "width": 400, "height": 225 } ] }
                    }
                  },
                  "flexColumns": [
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "One More Time" } ] } } },
                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Daft Punk • 5:21" } ] } } }
                  ]
                }
              }
            }
            """;

        OnlineVideoSearchResult ytmVideo = Assert.Single(OnlineVideoResolver.ParseYouTubeMusicSearchJson(nonSquareTrackSearchJson, audioOnly: false));
        Assert.Equal("https://i.ytimg.com/vi/FxzBvqY5PP0/hqdefault.jpg", ytmVideo.ThumbnailUrl);

        string playlistContinuationJson = """
            {
              "contents": {
                "continuationItemViewModel": {
                  "continuationCommand": {
                    "innertubeCommand": {
                      "continuationCommand": { "token": "PLAYLIST_PAGE_2" }
                    }
                  }
                }
              }
            }
            """;

        (_, string? playlistToken) = OnlineVideoResolver.ParseYouTubeSearchPageJson(playlistContinuationJson, filter: OnlineVideoSearchFilter.Playlists);
        Assert.Equal("PLAYLIST_PAGE_2", playlistToken);
    }

    [Fact]
    public void ParseSoundCloudContainersAndPlaylist_ParsesAlbumsAndStubIds()
    {
        string albumsJson = """
            {
              "collection": [
                {
                  "id": 243583729,
                  "title": "Discovery",
                  "track_count": 14,
                  "duration": 3669986,
                  "artwork_url": "https://i1.sndcdn.com/artworks-abc-large.jpg",
                  "user": { "username": "Daft Punk" }
                }
              ]
            }
            """;
        OnlineVideoSearchResult album = Assert.Single(OnlineVideoResolver.ParseSoundCloudApiResultsJson(albumsJson, isContainer: true));
        Assert.True(album.IsContainer);
        Assert.True(album.IsAudioOnly);
        Assert.Equal("https://api.soundcloud.com/playlists/243583729", album.Url);
        Assert.Equal("Discovery", album.Title);
        Assert.Equal("Daft Punk", album.Channel);
        Assert.Equal("14 tracks", album.ViewCount);

        string playlistJson = """
            {
              "tracks": [
                { "id": 1001, "title": "One More Time", "duration": 320000, "policy": "ALLOW", "user": { "username": "Daft Punk" } },
                { "id": 1002 }
              ]
            }
            """;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (List<OnlineVideoSearchResult> tracks, List<long> stubs) = OnlineVideoResolver.ParseSoundCloudPlaylistJson(playlistJson, seen);
        Assert.Equal("https://api.soundcloud.com/tracks/1001", Assert.Single(tracks).Url);
        Assert.Equal(1002, Assert.Single(stubs));

        // Stub ID must not have poisoned the shared seen set before hydration.
        string hydratedJson = """
            [
              { "id": 1002, "title": "Aerodynamic", "duration": 212000, "policy": "ALLOW", "user": { "username": "Daft Punk" } }
            ]
            """;
        OnlineVideoSearchResult hydrated = Assert.Single(OnlineVideoResolver.ParseSoundCloudTrackArrayJson(hydratedJson, seen));
        Assert.Equal("Aerodynamic", hydrated.Title);
        Assert.Equal(
            "All tracks in this collection require SoundCloud Go+.",
            OnlineVideoResolver.FormatResolveError("All tracks in this collection require SoundCloud Go+."));
    }

    [Fact]
    public void ParseBandcampContainersAndHtml_ParsesAlbumsArtistsAndTracks()
    {
        string searchJson = """
            {
              "auto": {
                "results": [
                  { "type": "a", "name": "one", "band_name": "C418", "item_url_path": "https://c418.bandcamp.com/album/one", "art_id": 1911559443 },
                  { "type": "b", "name": "C418", "item_url_root": "https://c418.bandcamp.com", "img": "https://f4.bcbits.com/img/0025187517_23.jpg" }
                ]
              }
            }
            """;

        OnlineVideoSearchResult album = Assert.Single(OnlineVideoResolver.ParseBandcampApiResultsJson(searchJson, OnlineVideoSearchFilter.Albums));
        Assert.True(album.IsContainer);
        Assert.Equal("https://c418.bandcamp.com/album/one", album.Url);
        Assert.Equal("https://f4.bcbits.com/img/a1911559443_2.jpg", album.ThumbnailUrl);

        OnlineVideoSearchResult artist = Assert.Single(OnlineVideoResolver.ParseBandcampApiResultsJson(searchJson, OnlineVideoSearchFilter.Artists));
        Assert.True(artist.IsContainer);
        Assert.Equal("https://c418.bandcamp.com", artist.Url);
        Assert.Equal("C418", artist.Title);

        string albumHtml = "<script data-tralbum=\"{&quot;artist&quot;:&quot;C418&quot;,&quot;art_id&quot;:1911559443,&quot;trackinfo&quot;:[{&quot;title&quot;:&quot;cliffside hinson&quot;,&quot;title_link&quot;:&quot;/track/cliffside-hinson&quot;,&quot;duration&quot;:226.0,&quot;file&quot;:{}},{&quot;title&quot;:&quot;locked&quot;,&quot;title_link&quot;:null}]}\"></script>";
        OnlineVideoSearchResult track = Assert.Single(OnlineVideoResolver.ParseBandcampAlbumHtml(albumHtml, "https://c418.bandcamp.com"));
        Assert.False(track.IsContainer);
        Assert.Equal("https://c418.bandcamp.com/track/cliffside-hinson", track.Url);
        Assert.Equal("cliffside hinson", track.Title);
        Assert.Equal("3:46", track.Duration);
        Assert.Equal("C418", track.Channel);

        string artistHtml = """
            <li class="music-grid-item square"><a href="/album/wanderstop-fm"><img src="https://f4.bcbits.com/img/a0265938150_2.jpg" /><p class="title">Wanderstop FM</p></a></li>
            <ol data-client-items="[{&quot;title&quot;:&quot;Catacomb Snatch&quot;,&quot;page_url&quot;:&quot;/album/catacomb-snatch&quot;,&quot;art_id&quot;:2317982457}]"></ol>
            """;
        IReadOnlyList<OnlineVideoSearchResult> releases = OnlineVideoResolver.ParseBandcampArtistHtml(artistHtml, "https://c418.bandcamp.com");
        Assert.Equal(2, releases.Count);
        Assert.All(releases, r => Assert.True(r.IsContainer));
        Assert.Equal("https://c418.bandcamp.com/album/wanderstop-fm", releases[0].Url);
        Assert.Equal("https://c418.bandcamp.com/album/catacomb-snatch", releases[1].Url);
    }
}
