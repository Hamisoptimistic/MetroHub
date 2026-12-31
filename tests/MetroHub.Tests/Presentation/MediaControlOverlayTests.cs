using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Controls;
using Xunit;

using MetroHub.Core.Media;

using MetroHub.Presentation.Media;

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

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=mKCieTImjvU", "https://www.youtube.com/")]
    [InlineData("https://youtu.be/mKCieTImjvU", "https://www.youtube.com/")]
    [InlineData("https://www.twitch.tv/shroud", "https://www.twitch.tv/")]
    [InlineData("https://api.soundcloud.com/tracks/498963372", "https://soundcloud.com/")]
    [InlineData("https://c418.bandcamp.com/track/sweden", "https://bandcamp.com/")]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", "https://www.bilibili.com/")]
    [InlineData(@"C:\Videos\local.mp4", null)]
    [InlineData("", null)]
    public void ResolveFaviconRootUrl_NormalizesSupportedSources(string url, string? expected)
    {
        Assert.Equal(expected, MediaControlOverlayControl.ResolveFaviconRootUrl(url));
    }

    [Fact]
    public void ResolveAdjacentHistoryUrl_ReturnsNullWhenHistoryHasFewerThanTwoItems()
    {
        Assert.Null(OnlineMediaEngine.ResolveAdjacentHistoryUrl(null, "https://a.test", 1));
        Assert.Null(OnlineMediaEngine.ResolveAdjacentHistoryUrl(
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

        string? actual = OnlineMediaEngine.ResolveAdjacentHistoryUrl(history, currentUrl, delta);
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

            Assert.Equal(0.8, mgr.MediaEngine.Volume, precision: 3);
            Assert.False(mgr.MediaEngine.IsMuted);

            bool paused = mgr.MediaEngine.TogglePlayPause();
            Assert.True(paused);
            Assert.True(mgr.MediaEngine.IsPausedByUser);

            // Window hide/show cycle must preserve user-initiated pause.
            mgr.PauseVideo();
            mgr.ResumeVideo();
            Assert.True(mgr.MediaEngine.IsPausedByUser);

            mgr.MediaEngine.SetVolume(0.0, persist: false);
            Assert.True(mgr.MediaEngine.IsMuted);
            Assert.Equal(0.0, mgr.MediaEngine.Volume, precision: 3);

            bool mutedAfterToggle = mgr.MediaEngine.ToggleMute();
            Assert.False(mutedAfterToggle);
            Assert.Equal(0.5, mgr.MediaEngine.Volume, precision: 3);

            OnlineVideoPlaybackState state = mgr.MediaEngine.GetPlaybackState();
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
            overlay.Attach(mgr.MediaEngine, () => settings, () => { });

            overlay.SetActive(true);
            overlay.SetActive(false);

            using var host = new MediaControlOverlayHost();
            host.Attach(mgr.MediaEngine, () => settings, () => false, () => { });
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

    [Fact]
    public void OnlineVideoPlaybackState_TenArgConstructor_DefaultsQualityFields()
    {
        var state = new OnlineVideoPlaybackState(
            true, false, false, 0.75,
            TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(60),
            true, false, true, false);

        Assert.Empty(state.AvailableQualities);
        Assert.Equal(0, state.ActiveQualityHeight);
    }

    [Fact]
    public void BackdropManager_SelectOnlineVideoQuality_NormalizesSavesPerVideoAndGuardsMode()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://example.com/watch?v=1",
                OnlineVideoMaxHeight = 1080,
                OnlineVideoHistory =
                [
                    new OnlineVideoHistoryItem("https://example.com/watch?v=1", "Demo Video")
                ]
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            Assert.True(mgr.MediaEngine.SelectQuality(2160));
            Assert.Equal(1080, settings.OnlineVideoMaxHeight);
            Assert.Equal(2160, settings.OnlineVideoHistory[0].PreferredHeight);
            Assert.Equal(2160, OnlineMediaEngine.GetEffectiveOnlineVideoHeight(settings, settings.OnlineVideoUrl));

            Assert.True(mgr.MediaEngine.SelectQuality(480));
            Assert.Equal(1080, settings.OnlineVideoMaxHeight);
            Assert.Equal(1080, settings.OnlineVideoHistory[0].PreferredHeight);

            settings.BackdropType = "Mica";
            Assert.False(mgr.MediaEngine.SelectQuality(1440));
            Assert.Equal(1080, settings.OnlineVideoHistory[0].PreferredHeight);
            Assert.Equal(1080, OnlineMediaEngine.GetEffectiveOnlineVideoHeight(settings, "https://example.com/other"));
        });
    }

    [Fact]
    public void BackdropManager_ResolveOnlineVideoRetry_RetriesSameHeightOnceBefore1080pFallback()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://example.com/watch?v=4k",
                OnlineVideoMaxHeight = 2160
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            DateTime t0 = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal(OnlineVideoRetryAction.RetrySameHeight, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=4k", t0, 2160));
            Assert.Equal(OnlineVideoRetryAction.FallbackTo1080p, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=4k", t0.AddSeconds(1), 2160));
            Assert.Equal(OnlineVideoRetryAction.None, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=4k", t0.AddSeconds(2), 2160));

            // After 4-hour CDN expiry (well past 20s cooldown), retry is allowed again.
            Assert.Equal(OnlineVideoRetryAction.RetrySameHeight, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=4k", t0.AddHours(4), 2160));
        });
    }

    [Fact]
    public void BackdropManager_ResolveOnlineVideoRetry_At1080p_DoesNotLoopImmediately()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => new AppSettings { BackdropType = "OnlineVideo", OnlineVideoMaxHeight = 1080 },
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            DateTime t0 = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal(OnlineVideoRetryAction.RetrySameHeight, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=hd", t0, 1080));
            Assert.Equal(OnlineVideoRetryAction.None, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=hd", t0.AddSeconds(2), 1080));
            Assert.Equal(OnlineVideoRetryAction.None, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=other", t0.AddSeconds(5), 1080));
            Assert.Equal(OnlineVideoRetryAction.RetrySameHeight, mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=other", t0.AddSeconds(25), 1080));
        });
    }

    [Fact]
    public void BackdropManager_HandleVideoPlaybackFailed_UsesSameHeightFirstBefore1080pFallback()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://example.com/watch?v=4k",
                OnlineVideoMaxHeight = 2160
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            mgr.HandleVideoPlaybackFailed("https://cdn.example/2160.mp4", "403 Forbidden");

            // First failure consumed same-height retry only; next immediate failure falls back to 1080p.
            Assert.Equal(
                OnlineVideoRetryAction.FallbackTo1080p,
                mgr.MediaEngine.ResolveRetry("https://example.com/watch?v=4k", DateTime.UtcNow.AddSeconds(1), 2160));
        });
    }

    [Fact]
    public void MediaControlOverlayControl_QualityButton_VisibilityAndLabelReflectActiveQuality()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = "https://example.com/watch?v=4k",
                OnlineVideoMaxHeight = 2160
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            overlay.Attach(mgr.MediaEngine, () => settings, () => { });

            var qualityButton = Assert.IsType<Button>(overlay.FindName("QualityButton"));
            var qualityText = Assert.IsType<TextBlock>(overlay.FindName("QualityButtonText"));
            var qualityMenu = Assert.IsType<ContextMenu>(overlay.FindName("QualityMenu"));

            // Direct URL / empty variants -> Collapsed
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                true, false, false, false, [], 0));
            Assert.Equal(Visibility.Collapsed, qualityButton.Visibility);

            // Single variant (e.g. Live with 1 stream) -> Collapsed
            IReadOnlyList<ResolvedVideoQuality> singleVariant =
            [
                new(1080, "1080p", "https://cdn.example/1080.m3u8", false)
            ];
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.Zero,
                false, true, false, false, singleVariant, 1080));
            Assert.Equal(Visibility.Collapsed, qualityButton.Visibility);

            // Multiple variants while inactive -> Collapsed
            IReadOnlyList<ResolvedVideoQuality> multiVariants =
            [
                new(2160, "4K", "https://cdn.example/2160.mp4", true),
                new(1440, "2K", "https://cdn.example/1440.mp4", true),
                new(1080, "1080p", "https://cdn.example/1080.mp4", true),
                new(720, "720p", "https://cdn.example/720.mp4", true)
            ];
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                false, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                true, false, false, false, multiVariants, 2160));
            Assert.Equal(Visibility.Collapsed, qualityButton.Visibility);
            Assert.Equal(54.0, qualityButton.Width);
            Assert.Equal(14.0, qualityText.FontSize);

            // Active playback with fallback 1080p despite settings.OnlineVideoMaxHeight == 2160 -> shows "1080p"
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                true, false, false, false, multiVariants, 1080));
            Assert.Equal(Visibility.Visible, qualityButton.Visibility);
            Assert.Equal("1080p", qualityText.Text);
            Assert.Equal(4, qualityMenu.Items.Count);

            for (int i = 0; i < qualityMenu.Items.Count; i++)
            {
                var rowItem = Assert.IsType<MenuItem>(qualityMenu.Items[i]);
                Assert.Equal((int)rowItem.Tag == 1080, rowItem.IsChecked);
            }

            // Switching active height to 2160 -> shows "4K"
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                true, false, false, false, multiVariants, 2160));
            Assert.Equal("4K", qualityText.Text);
        });
    }

    [Fact]
    public void MediaControlOverlayControl_QualityPopup_TracksIsInteractingAndClosesOnSetActiveFalseAndSelect()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = "https://example.com/watch?v=4k",
                OnlineVideoMaxHeight = 2160
            };

            var window = new Window
            {
                Width = 800,
                Height = 60,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.None
            };
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            window.Content = overlay;
            window.Show();
            try
            {
                overlay.Attach(mgr.MediaEngine, () => settings, () => { });
                overlay.SetActive(true);

                IReadOnlyList<ResolvedVideoQuality> variants =
                [
                    new(2160, "4K", "https://cdn.example/2160.mp4", true),
                    new(1080, "1080p", "https://cdn.example/1080.mp4", true)
                ];
                overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                    true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                    true, false, false, false, variants, 2160));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                var qualityButton = Assert.IsType<Button>(overlay.FindName("QualityButton"));
                var qualityMenu = Assert.IsType<ContextMenu>(overlay.FindName("QualityMenu"));

                int interactionCompletedCount = 0;
                overlay.InteractionCompleted += () => interactionCompletedCount++;

                qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.True(qualityMenu.IsOpen);
                Assert.True(overlay.IsInteracting);

                overlay.CloseMenus();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.False(qualityMenu.IsOpen);
                Assert.False(overlay.IsInteracting);
                Assert.Equal(1, interactionCompletedCount);

                qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.True(qualityMenu.IsOpen);
                Assert.True(overlay.IsInteracting);

                overlay.SetActive(false);
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.False(qualityMenu.IsOpen);
                Assert.False(overlay.IsInteracting);

                overlay.SetActive(true);
                overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                    true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                    true, false, false, false, variants, 2160));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.True(qualityMenu.IsOpen);

                var row1080 = Assert.IsType<MenuItem>(qualityMenu.Items[1]);
                row1080.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.False(qualityMenu.IsOpen);
                Assert.False(overlay.IsInteracting);
                Assert.Equal(2160, settings.OnlineVideoMaxHeight);
                Assert.Equal(1080, OnlineMediaEngine.GetEffectiveOnlineVideoHeight(settings, settings.OnlineVideoUrl));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MediaControlOverlayControl_LiveBadge_ReflectsLiveBehindAndBufferingStates()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = "https://example.com/live"
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            overlay.Attach(mgr.MediaEngine, () => settings, () => { });

            var liveBadge = Assert.IsType<Button>(overlay.FindName("LiveBadge"));
            var liveDot = Assert.IsAssignableFrom<UIElement>(overlay.FindName("LiveDot"));
            var liveWave1 = Assert.IsAssignableFrom<UIElement>(overlay.FindName("LiveWave1"));
            var liveBufferSpinner = Assert.IsAssignableFrom<UIElement>(overlay.FindName("LiveBufferSpinner"));

            // Live at edge -> red pill + broadcast waves
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.Zero,
                false, true, false, false, [], 0, IsBuffering: false, IsBehindLive: false));
            Assert.Equal(Visibility.Visible, liveBadge.Visibility);
            Assert.Equal("Reload Live", liveBadge.ToolTip);
            Assert.Equal(Visibility.Visible, liveDot.Visibility);
            Assert.Equal(Visibility.Visible, liveWave1.Visibility);
            Assert.Equal(Visibility.Collapsed, liveBufferSpinner.Visibility);

            // Behind live (after pause) -> jump to live prompt, waves stopped
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.Zero,
                false, true, false, false, [], 0, IsBuffering: false, IsBehindLive: true));
            Assert.Equal("Jump to Live", liveBadge.ToolTip);
            Assert.Equal(Visibility.Visible, liveDot.Visibility);
            Assert.Equal(Visibility.Collapsed, liveWave1.Visibility);
            Assert.Equal(Visibility.Collapsed, liveBufferSpinner.Visibility);

            // Buffering live -> spinner visible, dot and waves hidden
            overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                true, false, false, 1.0, TimeSpan.Zero, TimeSpan.Zero,
                false, true, false, false, [], 0, IsBuffering: true, IsBehindLive: false));
            Assert.Equal("Buffering Live", liveBadge.ToolTip);
            Assert.Equal(Visibility.Visible, liveBufferSpinner.Visibility);
            Assert.Equal(Visibility.Collapsed, liveDot.Visibility);
            Assert.Equal(Visibility.Collapsed, liveWave1.Visibility);
        });
    }

    [Fact]
    public void BackdropManager_JumpToOnlineVideoLive_ReturnsFalseWhenNotPlayingLiveStream()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://example.com/vod"
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            Assert.False(mgr.MediaEngine.JumpToLive());
            OnlineVideoPlaybackState state = mgr.MediaEngine.GetPlaybackState();
            Assert.False(state.IsBuffering);
            Assert.False(state.IsBehindLive);
        });
    }

    [Fact]
    public void MediaControlOverlayControl_HistoryPopup_ListsAllItemsAndSelectsVideo()
    {
        WpfTestHost.RunSta(() =>
        {
            var history = new List<OnlineVideoHistoryItem>();
            for (int i = 0; i < 25; i++)
            {
                history.Add(new OnlineVideoHistoryItem(
                    $"https://example.com/watch?v={i}",
                    i == 0
                        ? "🌴 Video_0_With_A_Very_Long_Title_For_Ellipsis_Check 🎬"
                        : $"Video_{i}_With_A_Very_Long_Title_For_Ellipsis_Check"));
            }

            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = history[0].Url,
                OnlineVideoHistory = history
            };

            var window = new Window
            {
                Width = 800,
                Height = 60,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.None
            };
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            window.Content = overlay;
            window.Show();
            try
            {
                overlay.Attach(mgr.MediaEngine, () => settings, () => { });
                overlay.SetActive(true);
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                var historyButton = Assert.IsType<Button>(overlay.FindName("HistoryButton"));
                var historyMenu = Assert.IsType<ContextMenu>(overlay.FindName("HistoryMenu"));
                Assert.True(historyButton.IsEnabled);

                historyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                Assert.True(historyMenu.IsOpen);
                Assert.True(overlay.IsInteracting);
                Assert.Equal(25, historyMenu.Items.Count);

                var firstItem = Assert.IsType<MenuItem>(historyMenu.Items[0]);
                var lastItem = Assert.IsType<MenuItem>(historyMenu.Items[24]);
                Assert.True(firstItem.IsChecked);
                Assert.False(lastItem.IsChecked);
                var headerBlock = Assert.IsType<TextBlock>(firstItem.Header);
                Assert.Equal("Video_0_With_A_Very_Long_Title_For_Ellipsis_Check", headerBlock.Text);
                Assert.Equal(TextTrimming.CharacterEllipsis, headerBlock.TextTrimming);

                lastItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                Assert.False(historyMenu.IsOpen);
                Assert.False(overlay.IsInteracting);
                Assert.Equal(history[24].Url, settings.OnlineVideoUrl);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void BackdropManager_FormatOnlineVideoInfo_FormatsSplitAndLiveStreams()
    {
        var splitResolution = new OnlineVideoResolution(
            "https://cdn.example.com/v.mp4",
            "Split Video",
            IsDirect: false,
            AudioStreamUrl: "https://cdn.example.com/a.m4a",
            Qualities:
            [
                new ResolvedVideoQuality(
                    1080, "1080p", "https://cdn.example.com/v.mp4", UsesSplitAudio: true,
                    CodecShort: "h264", Fps: 60, VideoBitrateKbps: 4820,
                    DynamicRange: "SDR", FileSizeBytes: 209_715_200)
            ],
            AudioCodec: "mp4a.40.2",
            AudioBitrateKbps: 192,
            AudioFileSizeBytes: 50_751_078);

        OnlineVideoInfo splitInfo = OnlineVideoResolver.FormatOnlineVideoInfo(
            splitResolution, 1080, 1920, 1080,
            isActive: true, isPaused: false, isBuffering: false, bufferingProgress: 1.0, isLive: false);

        Assert.Equal("1920 × 1080 @ 60 fps", splitInfo.Resolution);
        Assert.Equal("Video: AVC (H.264) / Audio: AAC", splitInfo.Codecs);
        Assert.Equal("Video: 4,820 kbps / Audio: 192 kbps", splitInfo.Bitrate);
        Assert.Equal("Playing · 100%", splitInfo.Buffer);
        Assert.Equal("SDR", splitInfo.Range);
        Assert.Equal("248.4 MB", splitInfo.Size);

        var liveResolution = new OnlineVideoResolution(
            "https://cdn.example.com/live.m3u8",
            "Live Stream",
            IsDirect: false,
            IsLive: true,
            Qualities:
            [
                new ResolvedVideoQuality(
                    2160, "4K", "https://cdn.example.com/live.m3u8", UsesSplitAudio: false,
                    CodecShort: "vp9", Fps: 30, VideoBitrateKbps: 12000,
                    DynamicRange: "HDR10", MuxedAudioCodec: "opus")
            ]);

        OnlineVideoInfo liveInfo = OnlineVideoResolver.FormatOnlineVideoInfo(
            liveResolution, 2160, 3840, 2160,
            isActive: true, isPaused: false, isBuffering: true, bufferingProgress: 0.42, isLive: true);

        Assert.Equal("3840 × 2160 @ 30 fps", liveInfo.Resolution);
        Assert.Equal("Video: VP9 / Audio: Opus", liveInfo.Codecs);
        Assert.Equal("Video: 12,000 kbps / Audio: Muxed", liveInfo.Bitrate);
        Assert.Equal("Buffering · 42%", liveInfo.Buffer);
        Assert.Equal("HDR10", liveInfo.Range);
        Assert.Equal("Live", liveInfo.Size);
    }

    [Fact]
    public void MediaControlOverlayControl_InfoFlyout_OpensPopulatesAndTracksIsInteracting()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                ShowMediaControlOverlay = true,
                OnlineVideoUrl = "https://example.com/watch?v=info"
            };

            var window = new Window
            {
                Width = 800,
                Height = 60,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.None
            };
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            window.Content = overlay;
            window.Show();
            try
            {
                overlay.Attach(mgr.MediaEngine, () => settings, () => { });
                overlay.SetActive(true);
                overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                    true, false, false, 1.0, TimeSpan.Zero, TimeSpan.FromMinutes(2),
                    true, false, false, false, [], 0));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                var infoButton = Assert.IsType<Button>(overlay.FindName("InfoButton"));
                var infoFlyout = Assert.IsType<Wpf.Ui.Controls.Flyout>(overlay.FindName("InfoFlyout"));
                Assert.True(infoButton.IsEnabled);

                infoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                Assert.True(infoFlyout.IsOpen);
                Assert.True(overlay.IsInteracting);
                Assert.Equal("Idle", Assert.IsType<TextBlock>(overlay.FindName("InfoBufferText")).Text);

                // Heartbeat tick on a single-quality stream must not close InfoFlyout.
                overlay.ApplyPlaybackState(new OnlineVideoPlaybackState(
                    true, false, false, 1.0, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2),
                    true, false, false, false, [], 0));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.True(infoFlyout.IsOpen);
                Assert.True(overlay.IsInteracting);

                overlay.CloseMenus();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

                Assert.False(infoFlyout.IsOpen);
                Assert.False(overlay.IsInteracting);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PickRandomHistoryUrl_ExcludesCurrentAndRequiresTwoItems()
    {
        var single = new List<OnlineVideoHistoryItem> { new("https://a", "A") };
        Assert.Null(OnlineMediaEngine.PickRandomHistoryUrl(single, "https://a", new Random(0)));

        var items = new List<OnlineVideoHistoryItem>
        {
            new("https://a", "A"),
            new("https://b", "B"),
            new("https://c", "C")
        };

        var rng = new Random(42);
        for (int i = 0; i < 20; i++)
        {
            string? picked = OnlineMediaEngine.PickRandomHistoryUrl(items, "https://b", rng);
            Assert.NotNull(picked);
            Assert.NotEqual("https://b", picked);
        }
    }

    [Fact]
    public void MediaControlOverlayControl_ShuffleToggle_SwitchesOnMediaEndedWithoutChangingCurrent()
    {
        WpfTestHost.RunSta(() =>
        {
            var settings = new AppSettings
            {
                BackdropType = "OnlineVideo",
                OnlineVideoUrl = "https://a",
                OnlineVideoHistory =
                [
                    new OnlineVideoHistoryItem("https://a", "A"),
                    new OnlineVideoHistoryItem("https://b", "B")
                ]
            };

            var window = new Window();
            using var mgr = new BackdropManager(
                window,
                () => settings,
                null, null, null, null, null, null, null, null,
                (_, _) => { });

            using var overlay = new MediaControlOverlayControl();
            overlay.Attach(mgr.MediaEngine, () => settings, () => { });

            var shuffleButton = Assert.IsType<Button>(overlay.FindName("ShuffleButton"));
            Assert.True(shuffleButton.IsEnabled);
            Assert.False(mgr.MediaEngine.IsShuffleEnabled);
            Assert.False(mgr.MediaEngine.HandleMediaEnded());

            mgr.MediaEngine.ToggleShuffle();
            Assert.True(mgr.MediaEngine.IsShuffleEnabled);
            // Turning shuffle on must keep current track playing.
            Assert.Equal("https://a", settings.OnlineVideoUrl);

            // MediaEnded advances to another item from recent history.
            Assert.True(mgr.MediaEngine.HandleMediaEnded());
            Assert.Equal("https://b", settings.OnlineVideoUrl);

            window.Close();
        });
    }
}
