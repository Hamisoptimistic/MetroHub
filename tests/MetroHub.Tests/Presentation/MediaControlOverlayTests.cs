using System;
using System.Collections.Generic;
using System.Windows;
using MetroHub.Core.Models;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Controls;
using Xunit;

namespace MetroHub.Tests;

public class MediaControlOverlayTests
{
    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(-15, "00:00")]
    [InlineData(84, "01:24")]
    [InlineData(3725, "1:02:05")]
    public void FormatTimestamp_FormatsSecondsAsExpected(int totalSeconds, string expected)
    {
        string actual = MediaControlOverlayControl.FormatTimestamp(TimeSpan.FromSeconds(totalSeconds));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ResolveAdjacentHistoryUrl_ReturnsNullWhenHistoryHasFewerThanTwoItems()
    {
        Assert.Null(BackdropManager.ResolveAdjacentHistoryUrl(null, "https://a.test", 1));
        Assert.Null(BackdropManager.ResolveAdjacentHistoryUrl(
            [new OnlineVideoHistoryItem("https://a.test", "A")],
            "https://a.test",
            1));
    }

    [Theory]
    [InlineData("https://a.test", 1, "https://b.test")]
    [InlineData("https://c.test", 1, "https://a.test")]
    [InlineData("https://a.test", -1, "https://c.test")]
    [InlineData("https://b.test", -1, "https://a.test")]
    [InlineData("https://unknown.test", 1, "https://b.test")]
    [InlineData("https://unknown.test", -1, "https://c.test")]
    public void ResolveAdjacentHistoryUrl_WrapsAcrossHistoryItems(string currentUrl, int delta, string expectedUrl)
    {
        List<OnlineVideoHistoryItem> history =
        [
            new("https://a.test", "A"),
            new("https://b.test", "B"),
            new("https://c.test", "C")
        ];

        string? actual = BackdropManager.ResolveAdjacentHistoryUrl(history, currentUrl, delta);
        Assert.Equal(expectedUrl, actual);
    }

    [Fact]
    public void BackdropManager_UserPauseAndVolumeState_BehavesConsistently()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://a.test",
                OnlineVideoVolume = 0.8,
                OnlineVideoHistory =
                [
                    new OnlineVideoHistoryItem("https://a.test", "A"),
                    new OnlineVideoHistoryItem("https://b.test", "B")
                ]
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            Assert.Equal(0.8, mgr.OnlineVideoVolume, precision: 3);
            Assert.False(mgr.IsOnlineVideoMuted);

            bool paused = mgr.ToggleOnlineVideoPlayPause();
            Assert.True(paused);
            Assert.True(mgr.IsOnlineVideoPaused);

            // Window hide/show cycle must preserve user-initiated pause.
            mgr.PauseVideo();
            mgr.ResumeVideo();
            Assert.True(mgr.IsOnlineVideoPaused);

            mgr.SetOnlineVideoVolume(0.0, persist: false);
            Assert.True(mgr.IsOnlineVideoMuted);
            Assert.Equal(0.0, mgr.OnlineVideoVolume, precision: 3);

            bool mutedAfterToggle = mgr.ToggleOnlineVideoMute();
            Assert.False(mutedAfterToggle);
            Assert.Equal(0.5, mgr.OnlineVideoVolume, precision: 3);

            OnlineVideoPlaybackState state = mgr.GetOnlineVideoPlaybackState();
            Assert.True(state.IsPaused);
            Assert.True(state.CanGoPrevious);
            Assert.True(state.CanGoNext);
        });
    }

    [Fact]
    public void MediaControlOverlayControl_AttachSetActiveDispose_UpdatesCleanly()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = "https://a.test",
                OnlineVideoHistory =
                [
                    new OnlineVideoHistoryItem("https://a.test", "A"),
                    new OnlineVideoHistoryItem("https://b.test", "B")
                ]
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            overlay.Attach(mgr, () => settings, () => { });

            overlay.SetActive(true);
            overlay.SetActive(false);

            using var host = new MediaControlOverlayHost();
            host.Attach(mgr, () => settings, () => false, () => { });
            Assert.Equal(Visibility.Visible, host.Visibility);

            settings.ShowMediaControlOverlay = false;
            host.SyncAvailability();
            Assert.Equal(Visibility.Collapsed, host.Visibility);
        });
    }

    [Fact]
    public void MediaControlOverlayControl_UsesWidgetSlidersWithExpectedWheelConfigAndNonZeroTracks()
    {
        WpfTestHost.RunSta(() =>
        {
            using var overlay = new MediaControlOverlayControl();
            overlay.Measure(new Size(1200, 46));
            overlay.Arrange(new Rect(0, 0, 1200, 46));
            overlay.UpdateLayout();

            var seekSlider = overlay.FindName("SeekSlider") as WidgetVolumeSlider;
            var volumeSlider = overlay.FindName("VolumeSlider") as WidgetVolumeSlider;
            Assert.NotNull(seekSlider);
            Assert.NotNull(volumeSlider);
            Assert.False(seekSlider!.IsMouseWheelEnabled);
            Assert.True(volumeSlider!.IsMouseWheelEnabled);

            double? observedValue = null;
            volumeSlider.ValueChanged += (_, v) => observedValue = v;
            volumeSlider.Value = 50;
            volumeSlider.Measure(new Size(105, 20));
            volumeSlider.Arrange(new Rect(0, 0, 105, 20));
            volumeSlider.UpdateLayout();

            Assert.Equal(50, observedValue);
            var fill = volumeSlider.FindName("ProgressFillContainer") as FrameworkElement;
            var unfilled = volumeSlider.FindName("TrackUnfilledContainer") as FrameworkElement;
            Assert.NotNull(fill);
            Assert.NotNull(unfilled);
            Assert.True(fill!.Width > 20, $"Expected ProgressFillContainer width > 20, got {fill.Width}");
            Assert.True(unfilled!.Width > 20, $"Expected TrackUnfilledContainer width > 20, got {unfilled.Width}");
        });
    }

    [Theory]
    [InlineData(true, 1.0, "\uE74F")]
    [InlineData(false, 0.0, "\uE992")]
    [InlineData(false, 0.2, "\uE993")]
    [InlineData(false, 0.5, "\uE994")]
    [InlineData(false, 0.9, "\uE995")]
    public void MediaControlOverlayControl_GetVolumeGlyph_MapsMuteAndLevels(bool isMuted, double volume, string expectedGlyph)
    {
        Assert.Equal(expectedGlyph, MediaControlOverlayControl.GetVolumeGlyph(isMuted, volume));
    }

    [Fact]
    public void MediaControlOverlayControl_UsesUniformSize16Mdl2IconsAndLibraryButton()
    {
        WpfTestHost.RunSta(() =>
        {
            using var overlay = new MediaControlOverlayControl();
            overlay.Measure(new Size(1200, 46));
            overlay.Arrange(new Rect(0, 0, 1200, 46));
            overlay.UpdateLayout();

            var prev = overlay.FindName("PrevButton") as System.Windows.Controls.Button;
            var playPause = overlay.FindName("PlayPauseButton") as System.Windows.Controls.Button;
            var next = overlay.FindName("NextButton") as System.Windows.Controls.Button;
            var mute = overlay.FindName("MuteButton") as System.Windows.Controls.Button;
            var library = overlay.FindName("OpenDialogButton") as System.Windows.Controls.Button;

            System.Windows.Controls.Button?[] buttons = [prev, playPause, next, mute, library];
            foreach (var button in buttons)
            {
                Assert.NotNull(button);
                var glyph = Assert.IsType<System.Windows.Controls.TextBlock>(button!.Content);
                Assert.Equal(16.0, glyph.FontSize);
            }

            Assert.Equal("\uE892", ((System.Windows.Controls.TextBlock)prev!.Content).Text);
            Assert.Equal("\uE769", ((System.Windows.Controls.TextBlock)playPause!.Content).Text);
            Assert.Equal("\uE893", ((System.Windows.Controls.TextBlock)next!.Content).Text);
            Assert.Equal("\uE995", ((System.Windows.Controls.TextBlock)mute!.Content).Text);
            Assert.Equal("\uE8F1", ((System.Windows.Controls.TextBlock)library!.Content).Text);
            Assert.Equal("Video Library", library.ToolTip);
        });
    }
}
