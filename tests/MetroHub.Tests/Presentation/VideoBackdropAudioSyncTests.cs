using System;
using MetroHub.Presentation.Controllers;
using Windows.Media.Playback;
using Xunit;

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
}
