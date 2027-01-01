using System;
using System.Buffers.Binary;
using MetroHub.Presentation.Controllers;
using Windows.Media.Playback;
using Xunit;

using MetroHub.Core.Media;

using MetroHub.Presentation.Media;

namespace MetroHub.Tests;

public class VideoBackdropAudioSyncTests
{
    private static readonly DateTime BaseUtc = new(2026, 12, 16, 0, 0, 10, DateTimeKind.Utc);

    [Theory]
    [InlineData(50, 1.0)]
    [InlineData(-99, 1.0)]
    [InlineData(80, 1.03)]
    [InlineData(-40, 0.97)]
    public void EvaluateDrift_InsideDeadzone_ReturnsNormalRateWithoutSeek(int driftMs, double currentRate)
    {
        TimeSpan videoPos = TimeSpan.FromSeconds(10) + TimeSpan.FromMilliseconds(driftMs);
        TimeSpan audioPos = TimeSpan.FromSeconds(10);

        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            videoPos,
            audioPos,
            BaseUtc,
            DateTime.MinValue,
            currentRate);

        Assert.Equal(1.0, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.False(result.UpdateCooldown);
    }

    [Theory]
    [InlineData(250, 1.03)]
    [InlineData(-250, 0.97)]
    public void EvaluateDrift_ModerateDriftAfterCooldown_NudgesPlaybackRate(int driftMs, double expectedRate)
    {
        TimeSpan videoPos = TimeSpan.FromSeconds(20) + TimeSpan.FromMilliseconds(driftMs);
        TimeSpan audioPos = TimeSpan.FromSeconds(20);

        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            videoPos,
            audioPos,
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(4),
            1.0);

        Assert.Equal(expectedRate, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.True(result.UpdateCooldown);
    }

    [Fact]
    public void EvaluateDrift_SameDirectionNudgeDuringCooldown_KeepsNudging()
    {
        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            TimeSpan.FromMilliseconds(10200),
            TimeSpan.FromMilliseconds(10000),
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(1),
            1.03);

        Assert.Equal(1.03, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.False(result.UpdateCooldown);
    }

    [Theory]
    [InlineData(200, 1.0)]
    [InlineData(-150, 1.03)]
    public void EvaluateDrift_NewOrFlippedNudgeDuringCooldown_HoldsNormalRate(int driftMs, double currentRate)
    {
        TimeSpan videoPos = TimeSpan.FromSeconds(10) + TimeSpan.FromMilliseconds(driftMs);
        TimeSpan audioPos = TimeSpan.FromSeconds(10);

        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            videoPos,
            audioPos,
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(2),
            currentRate);

        Assert.Equal(1.0, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.False(result.UpdateCooldown);
    }

    [Fact]
    public void EvaluateDrift_LargeDriftAfterCooldown_RequestsHardSeekAndUpdatesCooldown()
    {
        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            TimeSpan.FromMilliseconds(10501),
            TimeSpan.FromMilliseconds(10000),
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(4),
            1.03);

        Assert.Equal(1.0, result.PlaybackRate);
        Assert.True(result.ShouldSeek);
        Assert.True(result.UpdateCooldown);
    }

    [Fact]
    public void EvaluateDrift_LargeDriftDuringCooldown_SkipsHardSeek()
    {
        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            TimeSpan.FromMilliseconds(10600),
            TimeSpan.FromMilliseconds(10000),
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(2),
            1.0);

        Assert.Equal(1.0, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.False(result.UpdateCooldown);
    }

    [Theory]
    [InlineData(1200, 1.03)]
    [InlineData(-1200, 0.97)]
    public void EvaluateDrift_LargeDriftWhenSeekDisallowed_NudgesPlaybackRateWithoutSeek(int driftMs, double expectedRate)
    {
        TimeSpan videoPos = TimeSpan.FromSeconds(30) + TimeSpan.FromMilliseconds(driftMs);
        TimeSpan audioPos = TimeSpan.FromSeconds(30);

        DriftCorrection result = VideoBackdropAudioSync.EvaluateDrift(
            videoPos,
            audioPos,
            BaseUtc,
            BaseUtc - TimeSpan.FromSeconds(4),
            1.0,
            allowSeek: false);

        Assert.Equal(expectedRate, result.PlaybackRate);
        Assert.False(result.ShouldSeek);
        Assert.True(result.UpdateCooldown);
    }

    [Fact]
    public void FormatMediaFailedMessage_IncludesHResultWhenErrorMessageEmpty()
    {
        var ext = new InvalidOperationException("HTTP 403 Forbidden") { HResult = unchecked((int)0x80190193) };

        Assert.Equal(
            "SourceNotSupported (hr=0x80190193): HTTP 403 Forbidden",
            VideoBackdropAudioSync.FormatMediaFailedMessage(MediaPlayerError.SourceNotSupported, string.Empty, ext));
        Assert.Equal(
            "NetworkError (hr=0x80190193): Socket closed",
            VideoBackdropAudioSync.FormatMediaFailedMessage(MediaPlayerError.NetworkError, "Socket closed", ext));
        Assert.Equal(
            "Unknown: Audio failed",
            VideoBackdropAudioSync.FormatMediaFailedMessage(MediaPlayerError.Unknown, "", null));
    }

    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(199, true, 5)]
    [InlineData(500, false, 2)]
    public void EvaluatePendingSeek_BeforeAdvanceOrTimeout_RemainsPending(int advanceMs, bool isPlaying, int elapsedSeconds)
    {
        TimeSpan target = TimeSpan.FromSeconds(120);
        PendingSeekStatus status = VideoBackdropAudioSync.EvaluatePendingSeek(
            target,
            target + TimeSpan.FromMilliseconds(advanceMs),
            isPlaying,
            BaseUtc,
            BaseUtc + TimeSpan.FromSeconds(elapsedSeconds));

        Assert.Equal(PendingSeekStatus.Pending, status);
    }

    [Fact]
    public void EvaluatePendingSeek_WhenPlayingAndAdvancedPastTarget_ReturnsAdvanced()
    {
        TimeSpan target = TimeSpan.FromSeconds(120);
        PendingSeekStatus status = VideoBackdropAudioSync.EvaluatePendingSeek(
            target,
            target + TimeSpan.FromMilliseconds(200),
            isPlaying: true,
            BaseUtc,
            BaseUtc + TimeSpan.FromSeconds(1));

        Assert.Equal(PendingSeekStatus.Advanced, status);
    }

    [Fact]
    public void EvaluatePendingSeek_WhenStuckPastTimeout_ReturnsTimedOut()
    {
        TimeSpan target = TimeSpan.FromSeconds(120);
        PendingSeekStatus status = VideoBackdropAudioSync.EvaluatePendingSeek(
            target,
            target,
            isPlaying: false,
            BaseUtc,
            BaseUtc + TimeSpan.FromSeconds(6));

        Assert.Equal(PendingSeekStatus.TimedOut, status);
    }

    [Fact]
    public void TryParseMp4Sidx_ValidFragmentedHeader_ReturnsExactRangesAndDuration()
    {
        // ftyp (12B) + sidx v0 (32 + 2*12 = 56B)
        byte[] buf = new byte[12 + 56];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 12);
        "ftyp"u8.CopyTo(buf.AsSpan(4, 4));

        int sidxOff = 12;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(sidxOff, 4), 56);
        "sidx"u8.CopyTo(buf.AsSpan(sidxOff + 4, 4));
        buf[sidxOff + 8] = 0; // version 0
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(sidxOff + 16, 4), 44100); // timescale
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(sidxOff + 30, 2), 2); // refCount
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(sidxOff + 32 + 4, 4), 441000); // 10s
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(sidxOff + 44 + 4, 4), 220500); // 5s

        bool ok = VideoBackdropAudioSync.TryParseMp4Sidx(buf, out Mp4SidxInfo info);

        Assert.True(ok);
        Assert.Equal(11, info.InitEnd);
        Assert.Equal(12, info.SidxStart);
        Assert.Equal(67, info.SidxEnd);
        Assert.Equal(15.0, info.DurationSeconds);
    }

    [Fact]
    public void TryParseMp4Sidx_TruncatedSidx_ReturnsRangesWithNullDuration()
    {
        byte[] buf = new byte[12 + 16];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 12);
        "ftyp"u8.CopyTo(buf.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), 1640);
        "sidx"u8.CopyTo(buf.AsSpan(16, 4));

        bool ok = VideoBackdropAudioSync.TryParseMp4Sidx(buf, out Mp4SidxInfo info);

        Assert.True(ok);
        Assert.Equal(11, info.InitEnd);
        Assert.Equal(12, info.SidxStart);
        Assert.Equal(1651, info.SidxEnd);
        Assert.Null(info.DurationSeconds);
    }

    [Fact]
    public void TryParseMp4Sidx_WithoutSidx_ReturnsFalse()
    {
        byte[] buf = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 12);
        "ftyp"u8.CopyTo(buf.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), 12);
        "moov"u8.CopyTo(buf.AsSpan(16, 4));

        Assert.False(VideoBackdropAudioSync.TryParseMp4Sidx(buf, out _));
    }

    [Fact]
    public void BuildAudioDashMpd_EscapesUrlAndFormatsRanges()
    {
        var sidx = new Mp4SidxInfo(InitEnd: 722, SidxStart: 723, SidxEnd: 2362, DurationSeconds: 1337.748);
        string mpd = VideoBackdropAudioSync.BuildAudioDashMpd("https://example.com/audio?a=1&b=2", sidx);

        Assert.Contains("mediaPresentationDuration=\"PT1337.748S\"", mpd);
        Assert.Contains("<BaseURL>https://example.com/audio?a=1&amp;b=2</BaseURL>", mpd);
        Assert.Contains("indexRange=\"723-2362\"", mpd);
        Assert.Contains("<Initialization range=\"0-722\" />", mpd);
    }

    [Fact]
    public void IsVideoFrozenBehindAudio_DetectsStuckVideoWithoutBlockingNormalOrAudioBehind()
    {
        DateTime stallSince = DateTime.MinValue;
        TimeSpan stuckVideo = TimeSpan.FromSeconds(99.5);

        // First observation seeds stall timer; not frozen yet.
        Assert.False(VideoBackdropAudioSync.IsVideoFrozenBehindAudio(stuckVideo, stuckVideo, TimeSpan.FromSeconds(102), BaseUtc, ref stallSince));
        Assert.Equal(BaseUtc, stallSince);

        // Video still stuck and audio ahead after 500ms -> frozen (block backward DriftSeek).
        Assert.True(VideoBackdropAudioSync.IsVideoFrozenBehindAudio(stuckVideo, stuckVideo, TimeSpan.FromSeconds(103), BaseUtc + TimeSpan.FromMilliseconds(500), ref stallSince));

        // Audio behind stuck video -> do not block audio catching up.
        Assert.False(VideoBackdropAudioSync.IsVideoFrozenBehindAudio(stuckVideo, stuckVideo, TimeSpan.FromSeconds(98), BaseUtc + TimeSpan.FromSeconds(1), ref stallSince));

        // Video advances -> clears stall timer immediately.
        Assert.False(VideoBackdropAudioSync.IsVideoFrozenBehindAudio(TimeSpan.FromSeconds(100.0), stuckVideo, TimeSpan.FromSeconds(104), BaseUtc + TimeSpan.FromSeconds(2), ref stallSince));
        Assert.Equal(DateTime.MinValue, stallSince);
    }
}
