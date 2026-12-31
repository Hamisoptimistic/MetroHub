using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using Xunit;

using MetroHub.Core.Media;

using MetroHub.Presentation.Media;

namespace MetroHub.Tests;

public class VideoWallpaperTests
{
    [Theory]
    [InlineData("wallpaper.mp4", true)]
    [InlineData("clip.WEBM", true)]
    [InlineData("movie.mkv", true)]
    [InlineData("video.mov", true)]
    [InlineData("trailer.qt", true)]
    [InlineData("old.avi", true)]
    [InlineData("stream.wmv", true)]
    [InlineData("file.asf", true)]
    [InlineData("flash.flv", true)]
    [InlineData("flash2.f4v", true)]
    [InlineData("capture.ts", true)]
    [InlineData("dvd.vob", true)]
    [InlineData("sample.mpg", true)]
    [InlineData("sample.mpeg", true)]
    [InlineData("mobile.3gp", true)]
    [InlineData("divx_video.divx", true)]
    [InlineData("xvid_video.xvid", true)]
    [InlineData("photo.png", false)]
    [InlineData("photo.jpg", false)]
    [InlineData("photo.jpeg", false)]
    [InlineData("photo.webp", false)]
    [InlineData("document.pdf", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsVideoWallpaper_ValidatesSupportedFormats(string? path, bool expected)
    {
        bool actual = DailyWallpaperService.IsVideoWallpaper(path);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GetWallpaperFileDialogFilter_IncludesVideoAndImageFormats()
    {
        string filter = DailyWallpaperService.GetWallpaperFileDialogFilter();
        Assert.Contains("*.mp4", filter);
        Assert.Contains("*.webm", filter);
        Assert.Contains("*.mkv", filter);
        Assert.Contains("*.mov", filter);
        Assert.Contains("*.avi", filter);
        Assert.Contains("*.png", filter);
        Assert.Contains("*.jpg", filter);
    }

    [Fact]
    public void VideoWallpaper_MediaElement_ConfiguredForManualControl()
    {
        WpfTestHost.RunSta(() =>
        {
            var element = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                Volume = 0,
                IsMuted = true
            };

            Assert.Equal(MediaState.Manual, element.LoadedBehavior);
            Assert.Equal(MediaState.Manual, element.UnloadedBehavior);
            Assert.Equal(0, element.Volume);
            Assert.True(element.IsMuted);
            element.IsHitTestVisible = false;
            element.Focusable = false;
            Assert.False(element.IsHitTestVisible);
            Assert.False(element.Focusable);
        });
    }

    [Fact]
    public void VideoWallpaper_Teardown_ClearsSourceAndVisibility()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            var video = new MediaElement
            {
                Source = new Uri("http://localhost/dummy.mp4"),
                Visibility = Visibility.Visible
            };

            using var mgr = new BackdropManager(
                window,
                () => new AppSettings(),
                null, null, null,
                video,
                null, null, null, null,
                (_, _) => { });

            mgr.TeardownWallpaperVideo();

            Assert.Null(video.Source);
            Assert.Equal(Visibility.Collapsed, video.Visibility);
        });
    }

    [Theory]
    [InlineData("sample.webm", "not supported")]
    [InlineData("movie.mkv", "not supported")]
    [InlineData("video.mov", "not supported")]
    [InlineData("clip.flv", "not supported")]
    [InlineData("capture.ts", "not supported")]
    [InlineData("unknown.xyz", "not supported")]
    public void VideoWallpaper_MissingCodecMessage_ProvidesActionableGuidance(string file, string expectedSubstring)
    {
        string message = BackdropManager.GetMissingCodecMessage(file);
        Assert.Contains(expectedSubstring, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VideoWallpaper_OpensLocalVideoSuccessfully_WhenFileExists()
    {
        string videoPath = @"C:\Users\HamB\Pictures\Downloads\Video\neon-harbor-city-pixel-art-moewalls-com.mp4";
        if (!File.Exists(videoPath)) return;

        bool opened = false;
        string? failureReason = null;

        WpfTestHost.RunSta(() =>
        {
            var element = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                Volume = 0,
                IsMuted = true
            };

            element.MediaOpened += (_, _) => opened = true;
            element.MediaFailed += (_, e) => failureReason = e.ErrorException?.ToString() ?? "Unknown MediaFailed";

            element.Source = new Uri(videoPath, UriKind.Absolute);
            element.Play();

            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => frame.Continue = false;
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);

            element.Stop();
            element.Close();
        });

        Assert.Null(failureReason);
        Assert.True(opened);
    }

    [Theory]
    [InlineData("https://cdn.example.com/video.mp4", false, false, true)]
    [InlineData("https://cdn.example.com/video.mp4", true, false, false)]
    [InlineData("https://cdn.example.com/audio.m4a", false, true, false)]
    [InlineData("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8?expires=123", false, false, false)]
    [InlineData("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8?expires=123", false, true, false)]
    [InlineData(null, false, false, false)]
    public void CompositionVideoHost_ShouldUseNativeLooping_DisablesNativeLoopForLiveAudioAndHls(
        string? path,
        bool isLive,
        bool isAudioOnly,
        bool expected)
    {
        Assert.Equal(expected, CompositionVideoBackdropHost.ShouldUseNativeLooping(path, isLive, isAudioOnly));
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.01, 0)]
    [InlineData(0.5, 127)]
    [InlineData(1.0, 242)]
    public void CompositionVideoHost_ComputeScrimColor_ClampsAlphaToExpectedRange(double opacity, byte expectedAlpha)
    {
        Windows.UI.Color color = CompositionVideoBackdropHost.ComputeScrimColor(opacity);

        Assert.Equal(expectedAlpha, color.A);
        Assert.Equal(0, color.R);
        Assert.Equal(0, color.G);
        Assert.Equal(0, color.B);
    }

    [Theory]
    [InlineData(1920u, 1080u, 1920.0, 1122.0, 1920.0, 1080.0)]
    [InlineData(3840u, 2160u, 1920.0, 1122.0, 1995.0, 1122.0)]
    [InlineData(0u, 0u, 1920.0, 1032.0, 1920.0, 1032.0)]
    public void CompositionVideoHost_ComputeSurfaceSize_PreservesAspectAndDownscalesOversizedVideo(
        uint naturalW,
        uint naturalH,
        double targetW,
        double targetH,
        double expectedW,
        double expectedH)
    {
        Windows.Foundation.Size size = CompositionVideoBackdropHost.ComputeSurfaceSize(naturalW, naturalH, targetW, targetH);

        Assert.Equal(expectedW, size.Width);
        Assert.Equal(expectedH, size.Height);
    }

    [Fact]
    public void CompositionVideoHost_TryShowPauseStopDispose_UpdatesActiveStateCleanlyOnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var host = new CompositionVideoBackdropHost(window);

            bool shown = host.TryShowVideo(@"C:\nonexistent\test.mp4", dimOpacity: 0.5, parallaxEnabled: true, parallaxRatio: 0.25);

            Assert.True(shown);
            Assert.True(host.IsActive);
            Assert.Equal(@"C:\nonexistent\test.mp4", host.CurrentVideoPath);

            host.SetDimOpacity(0.75);
            host.SetParallax(enabled: true, ratio: 0.8);
            host.Pause();
            Assert.True(host.IsActive);

            host.Resume();
            Assert.True(host.IsActive);

            host.StopAndHide();
            Assert.False(host.IsActive);
            Assert.Null(host.CurrentVideoPath);
            Assert.Equal(TimeSpan.Zero, host.LastPlaybackPosition);
        });
    }

    [Fact]
    public void CompositionVideoHost_TryShowVideo_StartPaused_RemainsPaused()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var host = new CompositionVideoBackdropHost(window);

            bool shown = host.TryShowVideo(
                @"C:\nonexistent\test.mp4",
                dimOpacity: 0.5,
                parallaxEnabled: false,
                parallaxRatio: 0.0,
                muted: true,
                startPaused: true);

            Assert.True(shown);
            Assert.True(host.IsActive);
            Assert.False(host.IsPlaying);
        });
    }

    [Fact]
    public void CompositionVideoHost_StripsFluentCaptionFlags_FromShownBorderlessOwner()
    {
        WpfTestHost.RunSta(() =>
        {
            var owner = new MetroHub.Presentation.Views.BorderlessFluentWindow
            {
                Left = -32000,
                Top = -32000,
                Width = 64,
                Height = 64,
                ShowActivated = false
            };

            try
            {
                owner.Show();
                using var host = new CompositionVideoBackdropHost(owner);
                bool shown = host.TryShowVideo(@"C:\nonexistent\test.mp4", dimOpacity: 0.5, parallaxEnabled: false, parallaxRatio: 0.0);
                Assert.True(shown);

                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
                int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                Assert.Equal(0, style & 0x00C00000);
                Assert.Equal(0, exStyle & 0x00000100);
            }
            finally
            {
                owner.Close();
            }
        });
    }

    [Fact]
    public void CompositionVideoHost_StopAndHide_RestoresOriginalCaptionFlags()
    {
        WpfTestHost.RunSta(() =>
        {
            var owner = new MetroHub.Presentation.Views.BorderlessFluentWindow
            {
                Left = -32000,
                Top = -32000,
                Width = 64,
                Height = 64,
                ShowActivated = false
            };

            try
            {
                owner.Show();
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                int initialCaption = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & 0x00C00000;
                int initialEdge = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & 0x00000100;

                using var host = new CompositionVideoBackdropHost(owner);
                Assert.True(host.TryShowVideo(@"C:\nonexistent\test.mp4", dimOpacity: 0.5, parallaxEnabled: false, parallaxRatio: 0.0));
                Assert.Equal(0, NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & 0x00C00000);

                host.StopAndHide();

                Assert.Equal(initialCaption, NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & 0x00C00000);
                Assert.Equal(initialEdge, NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & 0x00000100);
            }
            finally
            {
                owner.Close();
            }
        });
    }

    [Fact]
    public void CompositionVideoHost_Pause_HidesBackdropWindowOnlyWhenRequested()
    {
        const uint gwHwndNext = 2;

        WpfTestHost.RunSta(() =>
        {
            var owner = new MetroHub.Presentation.Views.BorderlessFluentWindow
            {
                Left = -32000,
                Top = -32000,
                Width = 64,
                Height = 64,
                ShowActivated = false
            };

            try
            {
                owner.Show();
                IntPtr ownerHwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;

                using var host = new CompositionVideoBackdropHost(owner);
                Assert.True(host.TryShowVideo(@"C:\nonexistent\test.mp4", dimOpacity: 0.5, parallaxEnabled: false, parallaxRatio: 0.0));

                IntPtr backdropHwnd = NativeMethods.GetWindow(ownerHwnd, gwHwndNext);
                Assert.NotEqual(IntPtr.Zero, backdropHwnd);
                Assert.True(NativeMethods.IsWindowVisible(backdropHwnd));

                host.Pause(hideWindow: false);
                Assert.True(NativeMethods.IsWindowVisible(backdropHwnd));

                host.Pause(hideWindow: true);
                Assert.False(NativeMethods.IsWindowVisible(backdropHwnd));
            }
            finally
            {
                owner.Close();
            }
        });
    }

    [Fact]
    public void BackdropManager_CachesAndClearsScrollViewer_DuringCompositionVideoLifecycle()
    {
        string tempVideo = Path.Combine(Path.GetTempPath(), $"metrohub_comp_cache_{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(tempVideo, []);
        try
        {
            WpfTestHost.RunSta(() =>
            {
                var window = new Window();
                var rootGrid = new Grid();
                var host = new Grid();
                var image = new System.Windows.Controls.Image();
                var video = new MediaElement();
                var scrim = new Border();
                var scrollViewer = new ScrollViewer();
                var settings = new AppSettings
                {
                    BackdropType = "Wallpaper",
                    CustomWallpaperPath = tempVideo,
                    WallpaperOverlayEffect = "None"
                };

                using var mgr = new BackdropManager(
                    window,
                    () => settings,
                    rootGrid,
                    host,
                    image,
                    video,
                    scrim,
                    null,
                    null,
                    scrollViewer,
                    (_, _) => { });

                mgr.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                Assert.IsType<System.Windows.Media.BitmapCache>(scrollViewer.CacheMode);
                Assert.Equal(Visibility.Collapsed, host.Visibility);

                mgr.TeardownWallpaperVideo();

                Assert.Null(scrollViewer.CacheMode);
            });
        }
        finally
        {
            if (File.Exists(tempVideo)) File.Delete(tempVideo);
        }
    }

    [Theory]
    [InlineData(null, "(empty)")]
    [InlineData("   ", "(empty)")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData(@"C:\Videos\loop.mp4", @"C:\Videos\loop.mp4")]
    public void VideoWallpaperLog_SummarizeUrl_FormatsStandardInputs(string? input, string expected)
    {
        Assert.Equal(expected, VideoWallpaperLog.SummarizeUrl(input));
    }

    [Fact]
    public void VideoWallpaperLog_SummarizeUrl_TruncatesLongPathsAndQueries()
    {
        string longQueryUrl = "https://cdn.example.com/videoplayback?" + new string('a', 100);
        Assert.Equal("https://cdn.example.com/videoplayback?[query]", VideoWallpaperLog.SummarizeUrl(longQueryUrl));

        string longPathUrl = "https://aps31.playlist.ttvnw.net/v1/playlist/" + new string('x', 80) + "w5RA.m3u8";
        Assert.Equal("https://aps31.playlist.ttvnw.net/v1/playlist/xxxxx...xxxxxxxw5RA.m3u8", VideoWallpaperLog.SummarizeUrl(longPathUrl));
    }

    [Fact]
    public void VideoWallpaperLog_InfoAndShutdown_WritesAlignedEntryToLogFile()
    {
        string marker = "test_video_log_" + Guid.NewGuid().ToString("N");
        VideoWallpaperLog.Section("Test Session");
        VideoWallpaperLog.Info("Resolve", "OK", marker, "meta=vcodec=avc1");
        VideoWallpaperLog.Shutdown();

        Assert.True(File.Exists(VideoWallpaperLog.LogFilePath));
        string content = File.ReadAllText(VideoWallpaperLog.LogFilePath);
        Assert.Contains("Resolve    OK       " + marker, content);
        Assert.Contains(new string(' ', 38) + "meta=vcodec=avc1", content);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=cXikkEWoS5o", "YouTube (cXikkEWoS5o)")]
    [InlineData("https://www.bilibili.com/en/video/BV1wAtN69EU8?spm_id_from=333", "Bilibili (BV1wAtN69EU8)")]
    [InlineData("https://www.twitch.tv/vsnz", "Twitch (vsnz)")]
    [InlineData(@"C:\Videos\loop.mp4", "Local (loop.mp4)")]
    public void VideoWallpaperLog_FormatSourceLabel_FormatsKnownSources(string input, string expected)
    {
        Assert.Equal(expected, VideoWallpaperLog.FormatSourceLabel(input));
    }

    [Fact]
    public void VideoWallpaperLog_Card_WritesAlignedFieldsAndSkipsEmptyValues()
    {
        string marker = "card_" + Guid.NewGuid().ToString("N");
        VideoWallpaperLog.Card(
            "Playing (2K · YouTube)",
            ("Title", marker),
            ("Playing", "2560x1440 @ 60fps, VP9 (vp9), webm, https"),
            ("Skipped", null),
            ("Audio", "Split M4A (mp4a.40.2), 128 kbps, Volume 64%"));
        VideoWallpaperLog.Shutdown();

        string content = File.ReadAllText(VideoWallpaperLog.LogFilePath);
        Assert.Contains("  Title     : " + marker, content);
        Assert.Contains("  Playing   : 2560x1440 @ 60fps, VP9 (vp9), webm, https", content);
        Assert.DoesNotContain("Skipped", content);
    }
}
