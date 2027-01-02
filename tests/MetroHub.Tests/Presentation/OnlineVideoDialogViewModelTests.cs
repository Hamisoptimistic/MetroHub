using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Dialogs;
using Xunit;

using MetroHub.Core.Media;

namespace MetroHub.Tests;

[Collection("StorageTests")]
public class OnlineVideoDialogViewModelTests
{
    [Fact]
    public async Task SearchAsync_ResolvesPreviewWithQualityBadge_AndCancelHidesPreviewWithoutMutatingSettings()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        int originalHeight = current.OnlineVideoMaxHeight;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = null;
            current.OnlineVideoMaxHeight = 1440;
            current.OnlineVideoHistory = [];

            BitmapImage testIcon = CreateFrozenTestBitmap();
            var resolveCalls = new List<(string Url, int Height)>();
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, height, statusCallback, _) =>
                {
                    resolveCalls.Add((url, height));
                    statusCallback?.Invoke("Loading...");
                    return Task.FromResult(url.Contains("4k", StringComparison.OrdinalIgnoreCase)
                        ? new OnlineVideoResolution(
                            "https://stream.example.com/4k.mp4",
                            "Alpine Sunset",
                            IsDirect: false,
                            StreamMeta: "vcodec=av01 3840x2160@60",
                            ThumbnailUrl: "https://img.example.com/4k.jpg",
                            Duration: "12:34",
                            Channel: "Nature 4K",
                            IsLive: false,
                            Qualities:
                            [
                                new ResolvedVideoQuality(2160, "4K", "https://stream.example.com/4k.mp4", false, CodecShort: "av1")
                            ])
                        : new OnlineVideoResolution(
                            "https://cdn.example.com/loop.mp4",
                            "Direct Loop",
                            IsDirect: true,
                            FileExtension: "mp4"));
                },
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(testIcon));

            // Blank input does nothing
            vm.InputUrl = "   ";
            await vm.SearchAsync();
            Assert.Empty(resolveCalls);
            Assert.False(vm.HasPreview);
            Assert.False(vm.IsResolving);
            Assert.False(vm.HasError);

            // Resolved metadata populates preview with 4K badge, AV1 codec, host, favicon, and host-aware status
            vm.InputUrl = "  https://www.youtu.be/4k-sunset  ";
            await vm.SearchAsync();

            Assert.Single(resolveCalls);
            Assert.Equal(("https://www.youtu.be/4k-sunset", 1440), resolveCalls[0]);
            Assert.Equal("Fetching video info from youtu.be…", vm.ResolveStatus);
            Assert.True(vm.HasPreview);
            Assert.NotNull(vm.Preview);
            var preview = vm.Preview!;
            Assert.Equal("Alpine Sunset", preview.Title);
            Assert.Equal("Nature 4K", preview.Channel);
            Assert.Equal("12:34", preview.Duration);
            Assert.False(preview.IsLive);
            Assert.Equal("4K", preview.QualityLabel);
            Assert.Equal("AV1", preview.CodecLabel);
            Assert.True(preview.HasCodec);
            Assert.Equal("youtu.be", preview.SourceHost);
            Assert.True(preview.HasSourceHost);
            // Hand-off clears ResolvingSourceIcon and populates Preview.SourceIcon
            Assert.Null(vm.ResolvingSourceIcon);
            Assert.False(vm.HasResolvingSourceIcon);
            Assert.Same(testIcon, preview.SourceIcon);
            Assert.True(preview.HasSourceIcon);
            Assert.Null(current.OnlineVideoUrl);
            Assert.Empty(current.OnlineVideoHistory);

            // Single-quality stream hides pill picker and shows static text
            Assert.False(preview.HasQualityPicker);
            Assert.True(preview.ShowStaticQuality);

            // Cancel hides preview without saving, clears SourceIcon, and resets ResolveStatus
            vm.CancelPreviewOrResolve();
            Assert.False(vm.HasPreview);
            Assert.Null(vm.Preview);
            Assert.Null(preview.SourceIcon);
            Assert.Equal("Fetching video info…", vm.ResolveStatus);
            Assert.Null(current.OnlineVideoUrl);
            Assert.Empty(current.OnlineVideoHistory);

            // Direct video without StreamMeta falls back to active MaxHeight label and FileExtension
            vm.InputUrl = "https://cdn.example.com/loop.mp4";
            await vm.SearchAsync();
            Assert.True(vm.HasPreview);
            Assert.Equal("2K", vm.Preview!.QualityLabel);
            Assert.Equal("MP4", vm.Preview.CodecLabel);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoMaxHeight = originalHeight;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_MultiTierPreview_SwitchesCodecAndPersistsPreferredHeightPerVideo()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        int originalHeight = current.OnlineVideoMaxHeight;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = null;
            current.OnlineVideoMaxHeight = 1440;
            current.OnlineVideoHistory = [];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(
                    "https://stream.example.com/1440.webm",
                    "Coastline Drive",
                    IsDirect: false,
                    Qualities:
                    [
                        new ResolvedVideoQuality(2160, "4K", "https://stream.example.com/2160.webm", false, CodecShort: "av1"),
                        new ResolvedVideoQuality(1440, "2K", "https://stream.example.com/1440.webm", false, CodecShort: "vp9"),
                        new ResolvedVideoQuality(1080, "1080p", "https://stream.example.com/1080.mp4", false, CodecShort: "h264")
                    ])),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

            vm.InputUrl = "https://www.youtube.com/watch?v=coast";
            await vm.SearchAsync();

            var preview = vm.Preview!;
            Assert.True(preview.HasQualityPicker);
            Assert.False(preview.ShowStaticQuality);
            Assert.Equal([1080, 1440, 2160], preview.QualityOptions.Select(o => o.Height));
            Assert.Equal(1440, preview.SelectedQualityOption!.Height);
            Assert.Equal("VP9", preview.CodecLabel);

            preview.SelectedQualityOption = preview.QualityOptions[2];
            Assert.Equal("4K", preview.QualityLabel);
            Assert.Equal("AV1", preview.CodecLabel);

            vm.AddPreview();
            Assert.Equal(1440, current.OnlineVideoMaxHeight);
            Assert.Equal(2160, current.OnlineVideoHistory[0].PreferredHeight);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoMaxHeight = originalHeight;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_ThenAddPreview_DedupesPrependsPlaysLiveAndClearsInput()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        int originalHeight = current.OnlineVideoMaxHeight;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        var notified = new List<string>();
        void OnSettingChanged(string prop) => notified.Add(prop);
        SettingsService.Instance.SettingChanged += OnSettingChanged;

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = null;
            current.OnlineVideoMaxHeight = 1080;
            current.OnlineVideoHistory = [];
            for (int i = 1; i <= 12; i++)
            {
                current.OnlineVideoHistory.Add(new OnlineVideoHistoryItem($"https://example.com/old/{i}", $"Old {i}"));
            }

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(
                    "https://stream.example.com/a.mp4",
                    $"Title for {url}",
                    IsDirect: false,
                    StreamMeta: "1920x1080@60",
                    ThumbnailUrl: "https://img.example.com/a.jpg",
                    Duration: "4:20",
                    Channel: "Ambient Hub",
                    IsLive: false)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null));

            Assert.Equal(12, vm.HistoryItems.Count);

            // Search and Add first video
            vm.InputUrl = "  https://youtu.be/alpha  ";
            await vm.SearchAsync();
            Assert.True(vm.HasPreview);

            vm.AddPreview();

            Assert.False(vm.HasPreview);
            Assert.Equal(string.Empty, vm.InputUrl);
            Assert.Equal("OnlineVideo", current.BackdropType);
            Assert.Equal("https://youtu.be/alpha", current.OnlineVideoUrl);
            Assert.Equal(13, current.OnlineVideoHistory.Count);
            Assert.Equal(13, vm.HistoryItems.Count);
            Assert.Equal("https://youtu.be/alpha", vm.HistoryItems[0].Url);
            Assert.Equal("Title for https://youtu.be/alpha", vm.HistoryItems[0].Title);
            Assert.Equal("Ambient Hub", current.OnlineVideoHistory[0].Channel);
            Assert.Equal("4:20", current.OnlineVideoHistory[0].Duration);
            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.False(vm.HistoryItems[1].IsActive);
            Assert.Contains(nameof(AppSettings.BackdropType), notified);

            // Second Add moves new URL to index 0 and notifies OnlineVideoUrl
            notified.Clear();
            vm.InputUrl = "https://youtu.be/beta";
            await vm.SearchAsync();
            vm.AddPreview();

            Assert.Equal(14, vm.HistoryItems.Count);
            Assert.Equal("https://youtu.be/beta", vm.HistoryItems[0].Url);
            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.Equal("https://youtu.be/alpha", vm.HistoryItems[1].Url);
            Assert.False(vm.HistoryItems[1].IsActive);
            Assert.Contains(nameof(AppSettings.OnlineVideoUrl), notified);

            // Re-adding alpha with different casing dedupes instead of growing history
            vm.InputUrl = "HTTPS://YOUTU.BE/ALPHA";
            await vm.SearchAsync();
            vm.AddPreview();

            Assert.Equal(14, vm.HistoryItems.Count);
            Assert.Equal(14, current.OnlineVideoHistory.Count);
            Assert.Equal("HTTPS://YOUTU.BE/ALPHA", vm.HistoryItems[0].Url);
            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.Equal("https://youtu.be/beta", vm.HistoryItems[1].Url);
            Assert.False(vm.HistoryItems[1].IsActive);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoMaxHeight = originalHeight;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_FailureSetsErrorAndSupersedingOrCancelCancelsPrevious()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = "https://existing.example.com/video.mp4";
            current.OnlineVideoHistory = [];

            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thirdCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int callIndex = 0;

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                async (url, _, _, ct) =>
                {
                    int index = Interlocked.Increment(ref callIndex);
                    if (index == 1)
                    {
                        firstStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            firstCanceled.TrySetResult(true);
                            throw;
                        }
                    }

                    if (url.Contains("fail", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Unsupported link");
                    }

                    if (url.Contains("cancel-me", StringComparison.OrdinalIgnoreCase))
                    {
                        thirdStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            thirdCanceled.TrySetResult(true);
                            throw;
                        }
                    }

                    return new OnlineVideoResolution("https://stream.example.com/ok.mp4", "Recovered", IsDirect: false);
                },
                (_, _, _) => Task.FromResult<BitmapImage?>(null));

            vm.InputUrl = "https://youtu.be/slow";
            Task firstTask = vm.SearchAsync();
            await firstStarted.Task;
            Assert.True(vm.IsResolving);
            Assert.False(vm.IsNotResolving);
            Assert.True(vm.ShowPreviewCard);
            Assert.False(vm.HasPreview);

            // Second search cancels the first and fails cleanly with inline error
            vm.InputUrl = "https://youtu.be/fail";
            await vm.SearchAsync();
            await firstTask;

            Assert.True(await firstCanceled.Task);
            Assert.False(vm.IsResolving);
            Assert.True(vm.IsNotResolving);
            Assert.True(vm.HasError);
            Assert.False(vm.HasPreview);
            Assert.False(vm.ShowPreviewCard);
            Assert.Equal("Couldn't play that link. Check the URL and try again.", vm.ErrorText);
            Assert.Equal("https://existing.example.com/video.mp4", current.OnlineVideoUrl);

            // Subsequent valid search clears error and populates preview
            vm.InputUrl = "https://youtu.be/ok";
            await vm.SearchAsync();
            Assert.False(vm.HasError);
            Assert.True(vm.HasPreview);
            Assert.True(vm.ShowPreviewCard);
            Assert.Equal("Recovered", vm.Preview!.Title);

            // CancelPreviewOrResolve cancels an in-flight resolve and hides preview
            vm.InputUrl = "https://youtu.be/cancel-me";
            Task thirdTask = vm.SearchAsync();
            await thirdStarted.Task;
            Assert.True(vm.IsResolving);
            Assert.False(vm.HasPreview);
            Assert.True(vm.ShowPreviewCard);

            vm.CancelPreviewOrResolve();
            await thirdTask;

            Assert.True(await thirdCanceled.Task);
            Assert.False(vm.IsResolving);
            Assert.False(vm.HasError);
            Assert.False(vm.HasPreview);
            Assert.False(vm.ShowPreviewCard);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void SelectCard_SwitchesPlayingVideoImmediatelyAndPreservesHistory()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        var notified = new List<string>();
        void OnSettingChanged(string prop) => notified.Add(prop);
        SettingsService.Instance.SettingChanged += OnSettingChanged;

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = "https://youtu.be/first";
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://youtu.be/first", "First Video"),
                new OnlineVideoHistoryItem("https://youtu.be/second", "Second Video")
            ];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                (_, _, _) => Task.FromResult<BitmapImage?>(null));

            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.False(vm.HistoryItems[1].IsActive);

            vm.SelectCard(vm.HistoryItems[1]);

            Assert.Equal("https://youtu.be/second", current.OnlineVideoUrl);
            Assert.Equal("OnlineVideo", current.BackdropType);
            Assert.False(vm.HistoryItems[0].IsActive);
            Assert.True(vm.HistoryItems[1].IsActive);
            Assert.Equal(2, vm.HistoryItems.Count);
            Assert.Contains(nameof(AppSettings.BackdropType), notified);

            // Selecting again when already in OnlineVideo notifies OnlineVideoUrl
            notified.Clear();
            vm.SelectCard(vm.HistoryItems[0]);
            Assert.Equal("https://youtu.be/first", current.OnlineVideoUrl);
            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.False(vm.HistoryItems[1].IsActive);
            Assert.Contains(nameof(AppSettings.OnlineVideoUrl), notified);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void RemoveCard_InactivePreservesPlayback_ActiveStopsPlaybackAndDeletesCachedThumbnail()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        string activeUrl = "https://youtu.be/active-" + Guid.NewGuid().ToString("N");
        string inactiveUrl = "https://youtu.be/inactive-" + Guid.NewGuid().ToString("N");
        string activeThumbPath = OnlineVideoThumbnailCache.GetCachePath(activeUrl);
        string inactiveThumbPath = OnlineVideoThumbnailCache.GetCachePath(inactiveUrl);

        var notified = new List<string>();
        void OnSettingChanged(string prop) => notified.Add(prop);
        SettingsService.Instance.SettingChanged += OnSettingChanged;

        try
        {
            AppPaths.EnsureDirectory(activeThumbPath);
            File.WriteAllBytes(activeThumbPath, [1, 2, 3]);
            File.WriteAllBytes(inactiveThumbPath, [4, 5, 6]);

            current.BackdropType = "OnlineVideo";
            current.OnlineVideoUrl = activeUrl;
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem(activeUrl, "Active Video"),
                new OnlineVideoHistoryItem(inactiveUrl, "Inactive Video")
            ];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                (_, _, _) => Task.FromResult<BitmapImage?>(null));

            // Removing inactive card deletes its thumbnail cache and leaves OnlineVideoUrl untouched
            vm.RemoveCard(vm.HistoryItems[1]);
            Assert.Single(vm.HistoryItems);
            Assert.Single(current.OnlineVideoHistory);
            Assert.False(File.Exists(inactiveThumbPath));
            Assert.True(File.Exists(activeThumbPath));
            Assert.Equal(activeUrl, current.OnlineVideoUrl);
            Assert.Empty(notified);

            // Removing active card deletes its thumbnail cache, clears OnlineVideoUrl, and notifies BackdropManager
            vm.RemoveCard(vm.HistoryItems[0]);
            Assert.Empty(vm.HistoryItems);
            Assert.Empty(current.OnlineVideoHistory);
            Assert.False(File.Exists(activeThumbPath));
            Assert.Null(current.OnlineVideoUrl);
            Assert.Equal([nameof(AppSettings.OnlineVideoUrl)], notified);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
            if (File.Exists(activeThumbPath)) File.Delete(activeThumbPath);
            if (File.Exists(inactiveThumbPath)) File.Delete(inactiveThumbPath);
        }
    }

    [Fact]
    public async Task Dispose_CancelsThumbnailTasksAndClearsThumbnailReferences()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://youtu.be/thumb-fast", "Fast Thumb"),
                new OnlineVideoHistoryItem("https://youtu.be/thumb-slow", "Slow Thumb")
            ];

            var fastThumb = CreateFrozenTestBitmap();
            var fastGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thumbAssigned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                async (url, _, ct) =>
                {
                    if (url.Contains("fast", StringComparison.Ordinal))
                    {
                        await fastGate.Task;
                        return fastThumb;
                    }

                    slowStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        slowCanceled.TrySetResult(true);
                        throw;
                    }
                    return null;
                });

            OnlineVideoCardItem fastCard = vm.HistoryItems[0];
            fastCard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OnlineVideoCardItem.Thumbnail) && fastCard.Thumbnail is not null)
                {
                    thumbAssigned.TrySetResult();
                }
            };
            if (fastCard.Thumbnail is not null)
            {
                thumbAssigned.TrySetResult();
            }

            fastGate.TrySetResult();
            await thumbAssigned.Task;
            await slowStarted.Task;

            Assert.Same(fastThumb, fastCard.Thumbnail);

            vm.Dispose();

            Assert.True(await slowCanceled.Task);
            Assert.Null(fastCard.Thumbnail);
            Assert.Empty(vm.HistoryItems);
            Assert.Null(vm.Preview);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public void OnlineVideoDialog_LoadsAndMeasuresLayoutWithoutMissingResources()
    {
        var current = SettingsService.Instance.Current;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoUrl = "https://youtu.be/live-city";
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://youtu.be/live-city", "Tokyo Night Live", IsLive: true),
                new OnlineVideoHistoryItem("https://youtu.be/sunset", "Alpine Sunset", Duration: "12:34", Channel: "Nature 4K")
            ];

            WpfTestHost.RunSta(() =>
            {
                BitmapImage icon = CreateFrozenTestBitmap();
                var vm = new OnlineVideoDialogViewModel(
                    SettingsService.Instance,
                    null,
                    (_, _, _) => Task.FromResult<BitmapImage?>(null),
                    (_, _) => Task.FromResult<BitmapImage?>(icon))
                {
                    Preview = new OnlineVideoCardItem(
                        "https://youtu.be/preview",
                        "Preview Video",
                        duration: "3:45",
                        channel: "Preview Channel",
                        qualityLabel: "1080p",
                        codecLabel: "H.264")
                    {
                        SourceIcon = icon
                    }
                };

                var dlg = new OnlineVideoDialog(vm);
                Assert.Equal(Wpf.Ui.Controls.WindowCornerPreference.DoNotRound, dlg.WindowCornerPreference);
                dlg.ApplyTemplate();
                Assert.NotNull(dlg.Template);
                Assert.NotNull(dlg.Template.FindName("PART_CloseButton", dlg));

                dlg.Measure(new Size(780, 600));
                dlg.Arrange(new Rect(0, 0, 780, 600));
                dlg.UpdateLayout();

                // Verify skeleton loading state (with and without favicon) also measures and arranges cleanly
                vm.Preview = null;
                vm.IsResolving = true;
                dlg.Measure(new Size(780, 600));
                dlg.Arrange(new Rect(0, 0, 780, 600));
                dlg.UpdateLayout();

                vm.ResolvingSourceIcon = icon;
                dlg.Measure(new Size(780, 600));
                dlg.Arrange(new Rect(0, 0, 780, 600));
                dlg.UpdateLayout();

                Assert.NotNull(dlg.Content);

                dlg.Close();
                Assert.Empty(vm.HistoryItems);
                Assert.Null(vm.Preview);
            });
        }
        finally
        {
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public async Task SearchAsync_ShowsResolvingFaviconWhileLoading_AndHandsOffDelayedFaviconToPreview()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [];
            BitmapImage icon = CreateFrozenTestBitmap();

            // Case 1: Favicon arrives while resolver is still in flight
            var resolveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vmFastIcon = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                async (_, _, _, _) =>
                {
                    await resolveGate.Task;
                    return new OnlineVideoResolution("https://stream.example.com/a.mp4", "Fast Icon Video", IsDirect: false);
                },
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(icon));

            vmFastIcon.InputUrl = "https://kick.com/sneako/videos/123";
            Task fastSearch = vmFastIcon.SearchAsync();
            for (int i = 0; i < 40 && vmFastIcon.ResolvingSourceIcon is null; i++)
            {
                await Task.Delay(15);
            }

            Assert.True(vmFastIcon.IsResolving);
            Assert.Same(icon, vmFastIcon.ResolvingSourceIcon);

            resolveGate.SetResult();
            await fastSearch;

            Assert.Null(vmFastIcon.ResolvingSourceIcon);
            Assert.Same(icon, vmFastIcon.Preview!.SourceIcon);

            // Case 2: Resolver finishes before favicon downloads -> handoff still populates Preview.SourceIcon
            var faviconGate = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vmSlowIcon = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (_, _, _, _) => Task.FromResult(new OnlineVideoResolution("https://stream.example.com/b.mp4", "Slow Icon Video", IsDirect: false)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => faviconGate.Task);

            vmSlowIcon.InputUrl = "https://bilibili.com/video/BV1";
            await vmSlowIcon.SearchAsync();
            Assert.Null(vmSlowIcon.ResolvingSourceIcon);
            Assert.Null(vmSlowIcon.Preview!.SourceIcon);

            faviconGate.SetResult(icon);
            for (int i = 0; i < 40 && vmSlowIcon.Preview.SourceIcon is null; i++)
            {
                await Task.Delay(15);
            }

            Assert.Same(icon, vmSlowIcon.Preview.SourceIcon);
            Assert.Null(vmSlowIcon.ResolvingSourceIcon);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Theory]
    [InlineData("ERROR: [BiliLive] 25929837: Streamer is not live", "Streamer is not live.")]
    [InlineData("ERROR: [youtube] abc: Private video. Sign in if you've been granted access", "This video is private.")]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm you're not a bot", OnlineVideoResolver.BotBlockMessage)]
    [InlineData("ERROR: [youtube] abc: Video unavailable", "This video is unavailable.")]
    [InlineData("ERROR: [youtube] DjdUEyjx8GM: Unable to download API page: Failed to resolve 'www.youtube.com' ([Errno 11001] getaddrinfo failed)", "No internet connection. Check your network and try again.")]
    [InlineData("ERROR: Unsupported URL: https://example.com/page", "This link is not supported.")]
    [InlineData("Some unexpected internal stderr detail", "Couldn't play that link. Check the URL and try again.")]
    public void FormatResolveError_MapsKnownYtDlpMessagesAndFallsBackSafely(string rawMessage, string expected)
    {
        Assert.Equal(expected, OnlineVideoDialogViewModel.FormatResolveError(new InvalidOperationException(rawMessage)));
    }

    [Fact]
    public void FormatResolveError_TimeoutException_ReturnsFriendlyTimeoutMessage()
    {
        Assert.Equal(
            "Timed out checking this link. Try again.",
            OnlineVideoDialogViewModel.FormatResolveError(new TimeoutException("Online video resolution timed out.")));
    }

    [Fact]
    public async Task HistoryAndAddPreview_UseSourceIconFallbackOnlyWhenThumbnailIsMissing()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            BitmapImage thumb = CreateFrozenTestBitmap();
            BitmapImage icon = CreateFrozenTestBitmap();

            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://kick.com/sneako/videos/1", "Kick VOD"),
                new OnlineVideoHistoryItem("https://www.youtube.com/watch?v=abc", "YouTube Video", "https://i.ytimg.com/vi/abc/hqdefault.jpg")
            ];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (_, _, _, _) => Task.FromResult(new OnlineVideoResolution("https://stream.example.com/kick.m3u8", "Kick Live", IsDirect: false, IsLive: true)),
                (url, _, _) => Task.FromResult<BitmapImage?>(url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ? thumb : null),
                (_, _) => Task.FromResult<BitmapImage?>(icon));

            for (int i = 0; i < 40 && (vm.HistoryItems[0].SourceIcon is null || vm.HistoryItems[1].Thumbnail is null); i++)
            {
                await Task.Delay(15);
            }

            Assert.Null(vm.HistoryItems[0].Thumbnail);
            Assert.Same(icon, vm.HistoryItems[0].SourceIcon);
            Assert.True(vm.HistoryItems[0].HasSourceIcon);

            Assert.Same(thumb, vm.HistoryItems[1].Thumbnail);
            Assert.Null(vm.HistoryItems[1].SourceIcon);

            // Adding a resolved preview without a thumbnail preserves Preview.SourceIcon on the Recent card.
            vm.InputUrl = "https://kick.com/sneako";
            await vm.SearchAsync();
            Assert.Same(icon, vm.Preview!.SourceIcon);

            vm.AddPreview();
            Assert.Null(vm.HistoryItems[0].Thumbnail);
            Assert.Same(icon, vm.HistoryItems[0].SourceIcon);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_PlainText_UsesMemoryThumbs_PreviewsOnClick_AndReturnsToRecentOnAddOrClear()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = null;
            current.OnlineVideoHistory = [new OnlineVideoHistoryItem("https://example.com/recent", "Saved Video")];

            BitmapImage searchThumb = CreateFrozenTestBitmap();
            var diskThumbUrls = new List<string>();
            int memoryThumbCalls = 0;
            int resolveCalls = 0;
            string? lastSearchQuery = null;

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) =>
                {
                    resolveCalls++;
                    return Task.FromResult(new OnlineVideoResolution(
                        "https://stream.example.com/4k.mp4",
                        $"Resolved {url}",
                        IsDirect: false,
                        StreamMeta: "3840x2160@60",
                        Channel: "Walks"));
                },
                (url, _, _) =>
                {
                    lock (diskThumbUrls) diskThumbUrls.Add(url);
                    return Task.FromResult<BitmapImage?>(null);
                },
                (_, _) => Task.FromResult<BitmapImage?>(null),
                (query, _, _) =>
                {
                    lastSearchQuery = query;
                    return Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                    [
                        new OnlineVideoSearchResult("https://www.youtube.com/watch?v=r1", "Tokyo Rain", "https://i.ytimg.com/vi/r1/mqdefault.jpg", "10:00", "Walks", false, "1.2M views", "3 months ago"),
                        new OnlineVideoSearchResult("https://www.youtube.com/watch?v=r2", "Kyoto Live", null, null, "LiveCam", true, "15K views", null)
                    ]);
                },
                (_, _) =>
                {
                    memoryThumbCalls++;
                    return Task.FromResult<BitmapImage?>(searchThumb);
                },
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

            // Plain text triggers search, not direct resolve
            vm.InputUrl = "tokyo rain";
            await vm.SearchAsync();

            Assert.Equal("tokyo rain", lastSearchQuery);
            Assert.Equal(0, resolveCalls);
            Assert.True(vm.IsShowingSearchResults);
            Assert.False(vm.IsSearching);
            Assert.Equal("Results", vm.GridHeading);
            Assert.True(vm.ShowClearResultsButton);
            Assert.Equal(2, vm.SearchResults.Count);
            Assert.Same(vm.SearchResults, vm.ActiveItems);
            Assert.True(vm.SearchResults[0].IsSearchResult);
            Assert.Equal("1.2M views · 3 months ago", vm.SearchResults[0].MetaLine);
            Assert.True(vm.SearchResults[0].HasMetaLine);
            Assert.True(vm.SearchResults[1].IsLive);
            Assert.Equal("15K views", vm.SearchResults[1].MetaLine);
            Assert.False(vm.HistoryItems[0].HasMetaLine);

            for (int i = 0; i < 40 && vm.SearchResults[0].Thumbnail is null; i++)
            {
                await Task.Delay(15);
            }

            Assert.Same(searchThumb, vm.SearchResults[0].Thumbnail);
            lock (diskThumbUrls)
            {
                Assert.DoesNotContain("https://www.youtube.com/watch?v=r1", diskThumbUrls);
                Assert.DoesNotContain("https://www.youtube.com/watch?v=r2", diskThumbUrls);
            }
            Assert.True(memoryThumbCalls > 0);

            // Clicking a search card highlights it and opens Preview while keeping Results below
            vm.SelectCard(vm.SearchResults[0]);
            for (int i = 0; i < 40 && !vm.HasPreview; i++)
            {
                await Task.Delay(15);
            }

            Assert.True(vm.IsShowingSearchResults);
            Assert.True(vm.SearchResults[0].IsActive);
            Assert.False(vm.SearchResults[1].IsActive);
            Assert.True(vm.HasPreview);
            Assert.Equal("Resolved https://www.youtube.com/watch?v=r1", vm.Preview!.Title);

            // Cancel hides Preview and clears highlight while keeping Results
            vm.CancelPreviewOrResolve();
            Assert.False(vm.HasPreview);
            Assert.True(vm.IsShowingSearchResults);
            Assert.False(vm.SearchResults[0].IsActive);

            // Select again and Add -> saves to Recent, clears Results & InputUrl, returns to Recent
            vm.SelectCard(vm.SearchResults[0]);
            for (int i = 0; i < 40 && !vm.HasPreview; i++)
            {
                await Task.Delay(15);
            }

            vm.AddPreview();
            Assert.False(vm.IsShowingSearchResults);
            Assert.Equal("Recent", vm.GridHeading);
            Assert.Same(vm.HistoryItems, vm.ActiveItems);
            Assert.Empty(vm.SearchResults);
            Assert.Equal(string.Empty, vm.InputUrl);
            Assert.Equal("https://www.youtube.com/watch?v=r1", vm.HistoryItems[0].Url);
            Assert.True(vm.HistoryItems[0].IsActive);

            // Clearing InputUrl automatically returns from Results to Recent
            vm.InputUrl = "rain";
            await vm.SearchAsync();
            Assert.True(vm.IsShowingSearchResults);
            vm.InputUrl = string.Empty;
            Assert.False(vm.IsShowingSearchResults);
            Assert.Equal("Recent", vm.GridHeading);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_EmptyResultsAndUrlPaste_ReturnToRecentProperly()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [new OnlineVideoHistoryItem("https://example.com/recent", "Saved Video")];
            bool returnEmpty = true;

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution("https://stream.example.com/v.mp4", url, IsDirect: false)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                (_, _, _) => Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                    returnEmpty
                        ? []
                        : [new OnlineVideoSearchResult("https://www.youtube.com/watch?v=a", "Alpha")]),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

            // Empty search shows friendly error, keeps query, stays on Recent
            vm.InputUrl = "zzzznoresults";
            await vm.SearchAsync();
            Assert.False(vm.IsShowingSearchResults);
            Assert.Equal("No videos found.", vm.ErrorText);
            Assert.Equal("zzzznoresults", vm.InputUrl);

            // Non-empty search shows Results, then pasting a bare YouTube URL clears Results and previews URL
            returnEmpty = false;
            vm.InputUrl = "rain";
            await vm.SearchAsync();
            Assert.True(vm.IsShowingSearchResults);

            vm.InputUrl = "youtu.be/abc123";
            await vm.SearchAsync();
            Assert.False(vm.IsShowingSearchResults);
            Assert.True(vm.HasPreview);
            Assert.Equal("https://youtu.be/abc123", vm.Preview!.Url);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public void OnlineVideoDialog_LoadsXamlWithoutTemplateErrors()
    {
        WpfTestHost.RunSta(() =>
        {
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (_, _, _, _) => Task.FromResult(new OnlineVideoResolution("https://stream.example.com/v.mp4", "Test", IsDirect: false)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null));

            var dlg = new OnlineVideoDialog(vm);
            dlg.ApplyTemplate();
            Assert.True(dlg.Width > 0);
            Assert.True(dlg.Height > 0);

            // Verify Preview Card height stays identical across loading skeleton, 1-line title, and 2-line title
            var previewBorder = (System.Windows.Controls.Border)((System.Windows.Controls.Grid)dlg.Content).Children[1];
            double MeasurePreviewHeight()
            {
                previewBorder.Measure(new Size(1000, 400));
                return Math.Round(previewBorder.DesiredSize.Height, 1);
            }

            vm.IsResolving = true;
            double loadingHeight = MeasurePreviewHeight();

            vm.IsResolving = false;
            vm.Preview = new OnlineVideoCardItem("https://youtu.be/a", "Short Title", channel: "Chan", qualityLabel: "4K", codecLabel: "AV1");
            double oneLineHeight = MeasurePreviewHeight();

            vm.Preview = new OnlineVideoCardItem("https://youtu.be/b", "A Very Long Two Line Video Title That Wraps Across The Full Width Of The Preview Card Easily", channel: "Chan", qualityLabel: "4K", codecLabel: "AV1");
            double twoLineHeight = MeasurePreviewHeight();

            Assert.Equal(loadingHeight, oneLineHeight);
            Assert.Equal(loadingHeight, twoLineHeight);

            // Verify autocomplete overlay renders cleanly without template errors
            vm.SearchSuggestions.Add(new SearchSuggestionItem("tokyo rain"));
            vm.SearchSuggestions.Add(new SearchSuggestionItem("tokyo rain walk") { IsSelected = true });
            vm.IsSuggestionsOpen = true;
            dlg.UpdateLayout();
            Assert.True(vm.IsSuggestionsOpen);
            dlg.Close();
        });
    }

    [Fact]
    public async Task Suggestions_SkipUrlsAndShortQueries_NavigateAndAcceptWithoutReopening()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [];
            var suggestQueries = new List<string>();
            string? searchedQuery = null;

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution("https://stream.example.com/v.mp4", url, IsDirect: false)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                (query, _, _) =>
                {
                    searchedQuery = query;
                    return Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                        [new OnlineVideoSearchResult("https://www.youtube.com/watch?v=x1", "Tokyo Rain")]);
                },
                (_, _) => Task.FromResult<BitmapImage?>(null),
                (query, _, _) =>
                {
                    suggestQueries.Add(query);
                    return Task.FromResult<IReadOnlyList<string>>(["tokyo rain", "tokyo rain walk", "tokyo rain lofi"]);
                },
                suggestDebounce: TimeSpan.Zero);

            // Short query and URLs do not fetch suggestions
            vm.InputUrl = "t";
            vm.InputUrl = "https://youtu.be/abc";
            vm.InputUrl = "youtu.be/abc";
            await Task.Delay(25);
            Assert.Empty(suggestQueries);
            Assert.False(vm.IsSuggestionsOpen);

            // Normal query opens suggestions
            vm.InputUrl = "tokyo";
            for (int i = 0; i < 40 && !vm.IsSuggestionsOpen; i++)
            {
                await Task.Delay(15);
            }

            Assert.True(vm.IsSuggestionsOpen);
            Assert.Equal(3, vm.SearchSuggestions.Count);
            Assert.Equal(-1, vm.SelectedSuggestionIndex);

            // Arrow navigation wraps cleanly
            vm.MoveSuggestionSelection(1);
            Assert.Equal(0, vm.SelectedSuggestionIndex);
            Assert.True(vm.SearchSuggestions[0].IsSelected);

            vm.MoveSuggestionSelection(1);
            Assert.Equal(1, vm.SelectedSuggestionIndex);
            Assert.False(vm.SearchSuggestions[0].IsSelected);
            Assert.True(vm.SearchSuggestions[1].IsSelected);

            // Accepting closes dropdown, searches chosen suggestion, and does not re-open suggestions
            int countBeforeAccept = suggestQueries.Count;
            await vm.AcceptSuggestionAsync();
            await Task.Delay(25);

            Assert.Equal("tokyo rain walk", vm.InputUrl);
            Assert.Equal("tokyo rain walk", searchedQuery);
            Assert.False(vm.IsSuggestionsOpen);
            Assert.Equal(countBeforeAccept, suggestQueries.Count);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public async Task SearchAsync_StreamedResults_RevealsFirst16Immediately_LoadsThumbsLazily_AndPagesBuffer()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [];
            var gateAfterFirstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestedThumbs = new List<string>();
            var thumbsGate = new object();

            async IAsyncEnumerable<OnlineVideoSearchResult> FakeStream(
                string _,
                OnlineVideoSearchSource __,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                for (int i = 0; i < 35; i++)
                {
                    if (i == 16)
                    {
                        await gateAfterFirstBatch.Task.WaitAsync(ct);
                    }

                    yield return new OnlineVideoSearchResult(
                        $"https://www.youtube.com/watch?v=v{i}",
                        $"Video {i}",
                        $"https://i.ytimg.com/vi/v{i}/mqdefault.jpg",
                        "5:00",
                        "TestChannel");
                }
            }

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                youtubeSearcher: null,
                searchThumbnailLoader: (thumbUrl, _) =>
                {
                    if (thumbUrl is not null)
                    {
                        lock (thumbsGate) requestedThumbs.Add(thumbUrl);
                    }
                    return Task.FromResult<BitmapImage?>(null);
                },
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                streamSearcher: FakeStream);

            vm.InputUrl = "ambient rain";
            Task searchTask = vm.SearchAsync();

            // Wait until first 16 are revealed while items 16..34 are still blocked on the stream gate.
            for (int i = 0; i < 50 && vm.IsSearching; i++)
            {
                await Task.Delay(10);
            }

            Assert.False(vm.IsSearching);
            Assert.Equal(16, vm.SearchResults.Count);

            for (int i = 0; i < 50; i++)
            {
                lock (thumbsGate)
                {
                    if (requestedThumbs.Count == 16) break;
                }
                await Task.Delay(10);
            }

            lock (thumbsGate) Assert.Equal(16, requestedThumbs.Count);

            // Release the rest of the stream: items 16..34 stay buffered until scroll requests them.
            gateAfterFirstBatch.SetResult();
            await searchTask;

            Assert.Equal(16, vm.SearchResults.Count);
            lock (thumbsGate) Assert.Equal(16, requestedThumbs.Count);

            // Page 2: next 16 revealed and thumbnails requested only for them.
            Assert.Equal(16, vm.LoadMoreSearchResults());
            Assert.Equal(32, vm.SearchResults.Count);
            for (int i = 0; i < 50; i++)
            {
                lock (thumbsGate)
                {
                    if (requestedThumbs.Count == 32) break;
                }
                await Task.Delay(10);
            }
            lock (thumbsGate) Assert.Equal(32, requestedThumbs.Count);

            // Page 3: final 3 revealed; subsequent calls return 0.
            Assert.Equal(3, vm.LoadMoreSearchResults());
            Assert.Equal(35, vm.SearchResults.Count);
            Assert.Equal(0, vm.LoadMoreSearchResults());

            // Clear drops buffered and visible search items cleanly.
            vm.ClearSearchResults();
            Assert.Empty(vm.SearchResults);
            Assert.Equal(0, vm.LoadMoreSearchResults());
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public async Task SearchSource_TwitchAndKick_ShowLivePinHeading_OfflineHeading_AndBrandFlags()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [];
            int suggestCalls = 0;
            var liveGate = new TaskCompletionSource<OnlineVideoSearchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var searchedSources = new List<OnlineVideoSearchSource>();

            async IAsyncEnumerable<OnlineVideoSearchResult> FakeStream(
                string channel,
                OnlineVideoSearchSource source,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken __)
            {
                searchedSources.Add(source);
                await Task.CompletedTask;
                if (source == OnlineVideoSearchSource.Kick)
                {
                    yield return new OnlineVideoSearchResult($"https://kick.com/{channel}/videos/v1", "Kick VOD", null, "2:00:00", "xQc");
                }
                else if (source == OnlineVideoSearchSource.Twitch)
                {
                    yield return new OnlineVideoSearchResult("https://www.twitch.tv/videos/1", "Twitch VOD", "https://static-cdn.jtvnw.net/t.jpg", "1:00:00", "shroud");
                }
            }

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) =>
                {
                    suggestCalls++;
                    return Task.FromResult<IReadOnlyList<string>>(["rain 4k"]);
                },
                suggestDebounce: TimeSpan.Zero,
                streamSearcher: FakeStream,
                channelLiveChecker: (channel, source, _) =>
                    source == OnlineVideoSearchSource.Kick
                        ? liveGate.Task
                        : Task.FromResult<OnlineVideoSearchResult?>(null));

            Assert.True(vm.IsYouTubeSource);
            Assert.Equal("Search YouTube, or paste a link from Twitch, Kick, Bilibili, Rumble, SoundCloud, Bandcamp…", vm.SearchPlaceholder);

            // Switch to Kick: placeholder changes, autocomplete runs, and no auto-search runs.
            vm.SelectSearchSource(OnlineVideoSearchSource.Kick);
            Assert.True(vm.IsKickSource);
            Assert.Equal("Find a Kick streamer, or paste any link...", vm.SearchPlaceholder);
            int suggestBefore = suggestCalls;
            vm.InputUrl = "xqc";
            await Task.Delay(30);
            Assert.Equal(suggestBefore + 1, suggestCalls);
            Assert.Empty(searchedSources);

            // VODs appear immediately while live check is still in flight; then LIVE pins at index 0.
            await vm.SearchAsync();
            Assert.Single(vm.SearchResults);
            Assert.True(vm.SearchResults[0].IsKickCard);
            Assert.False(vm.SearchResults[0].IsLive);

            liveGate.SetResult(new OnlineVideoSearchResult("https://kick.com/xqc", "Live Stream", null, null, "xQc", IsLive: true));
            for (int i = 0; i < 40 && vm.SearchResults.Count < 2; i++)
            {
                await Task.Delay(10);
            }

            Assert.Equal("xQc is live", vm.GridHeading);
            Assert.True(vm.SearchResults[0].IsLive);
            Assert.Equal("https://kick.com/xqc", vm.SearchResults[0].Url);

            // Twitch offline shows friendly offline heading with no error.
            vm.SelectSearchSource(OnlineVideoSearchSource.Twitch);
            vm.InputUrl = "shroud";
            await vm.SearchAsync();
            Assert.Equal("shroud is offline", vm.GridHeading);
            Assert.False(vm.HasError);
            Assert.Single(vm.SearchResults);
            Assert.True(vm.SearchResults[0].IsTwitchCard);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
            current.OnlineVideoSearchSource = null;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void SearchSource_PersistsLastSelectionAndFallsBackToYouTube()
    {
        var current = SettingsService.Instance.Current;
        string? original = current.OnlineVideoSearchSource;
        try
        {
            current.OnlineVideoSearchSource = "NotASource";
            using (var fallbackVm = new OnlineVideoDialogViewModel(SettingsService.Instance))
            {
                Assert.True(fallbackVm.IsYouTubeSource);
                fallbackVm.SelectSearchSource(OnlineVideoSearchSource.YouTubeMusic);
            }

            Assert.Equal("YouTubeMusic", current.OnlineVideoSearchSource);
            using var reopenedVm = new OnlineVideoDialogViewModel(SettingsService.Instance);
            Assert.True(reopenedVm.IsYouTubeMusicSource);
        }
        finally
        {
            current.OnlineVideoSearchSource = original;
            SettingsService.Instance.Save();
        }
    }

    [Theory]
    [InlineData(0)] // Live check resolves before first VOD arrives
    [InlineData(5)] // Live check resolves mid-batch after 5 VODs
    public async Task SearchSource_LiveResolvesBeforeFirstPageComplete_StillShowsFull16AndLoadsAllThumbnails(int vodsBeforeLive)
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory = [];
            var vodsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var liveGate = new TaskCompletionSource<OnlineVideoSearchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestedThumbs = new HashSet<string>(StringComparer.Ordinal);
            var thumbsLock = new object();

            async IAsyncEnumerable<OnlineVideoSearchResult> FakeStream(
                string _,
                OnlineVideoSearchSource __,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                for (int i = 0; i < 20; i++)
                {
                    if (i == vodsBeforeLive)
                    {
                        await vodsGate.Task.WaitAsync(ct);
                    }

                    yield return new OnlineVideoSearchResult(
                        $"https://www.twitch.tv/videos/{i}",
                        $"VOD {i}",
                        $"https://static-cdn.jtvnw.net/v{i}.jpg",
                        "1:00:00",
                        "shroud");
                }
            }

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                null,
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                searchThumbnailLoader: (thumbUrl, _) =>
                {
                    if (thumbUrl is not null)
                    {
                        lock (thumbsLock) requestedThumbs.Add(thumbUrl);
                    }
                    return Task.FromResult<BitmapImage?>(null);
                },
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                streamSearcher: FakeStream,
                channelLiveChecker: (_, _, _) => liveGate.Task);

            vm.SelectSearchSource(OnlineVideoSearchSource.Twitch);
            vm.InputUrl = "shroud";
            Task searchTask = vm.SearchAsync();

            for (int i = 0; i < 50 && vm.SearchResults.Count < vodsBeforeLive; i++)
            {
                await Task.Delay(10);
            }

            // Complete live check while VOD stream is paused before page completion.
            liveGate.SetResult(new OnlineVideoSearchResult(
                "https://www.twitch.tv/shroud",
                "Live Stream",
                "https://static-cdn.jtvnw.net/live.jpg",
                null,
                "shroud",
                IsLive: true));

            for (int i = 0; i < 50 && !vm.SearchResults.Any(c => c.IsLive); i++)
            {
                await Task.Delay(10);
            }

            // Release remaining VODs so the first page completes to 16 total (1 live + 15 VODs).
            vodsGate.SetResult();
            await searchTask;

            Assert.False(vm.IsSearching);
            Assert.Equal("shroud is live", vm.GridHeading);
            Assert.Equal(16, vm.SearchResults.Count);
            Assert.True(vm.SearchResults[0].IsLive);

            for (int i = 0; i < 50; i++)
            {
                lock (thumbsLock)
                {
                    if (requestedThumbs.Count == 16) break;
                }
                await Task.Delay(10);
            }

            lock (thumbsLock)
            {
                Assert.Contains("https://static-cdn.jtvnw.net/live.jpg", requestedThumbs);
                for (int i = 0; i < 15; i++)
                {
                    Assert.Contains($"https://static-cdn.jtvnw.net/v{i}.jpg", requestedThumbs);
                }
                Assert.Equal(16, requestedThumbs.Count);
            }

            // Remaining 5 VODs (15..19) stay buffered for paging.
            Assert.Equal(5, vm.LoadMoreSearchResults());
            Assert.Equal(21, vm.SearchResults.Count);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
            current.OnlineVideoSearchSource = null;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void OnlineVideoCardItem_DetectsM3u8AndMp4ByPathExtension()
    {
        var hls = new OnlineVideoCardItem("https://cdn.example.com/live/playlist.m3u8?token=abc", "playlist");
        Assert.True(hls.IsM3u8Card);
        Assert.False(hls.IsMp4Card);

        var mp4 = new OnlineVideoCardItem("https://cdn.example.com/clips/loop.MP4?download=1", "loop");
        Assert.True(mp4.IsMp4Card);
        Assert.False(mp4.IsM3u8Card);

        var page = new OnlineVideoCardItem("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "video");
        Assert.False(page.IsM3u8Card);
        Assert.False(page.IsMp4Card);
    }

    [Theory]
    [InlineData("api.soundcloud.com", true, "Fetching audio info from SoundCloud…")]
    [InlineData("soundcloud.com", false, "Fetching audio info from SoundCloud…")]
    [InlineData("cdn.example.com", true, "Fetching audio info from cdn.example.com…")]
    [InlineData("youtu.be", false, "Fetching video info from youtu.be…")]
    [InlineData(null, true, "Fetching audio info…")]
    [InlineData(null, false, "Fetching video info…")]
    public void FormatFetchingStatus_UsesAudioLabelAndCleanSoundCloudName(string? host, bool isAudioOnly, string expected)
    {
        Assert.Equal(expected, OnlineVideoDialogViewModel.FormatFetchingStatus(host, isAudioOnly));
    }

    [Fact]
    public async Task PodcastsSource_SkipsSuggestionsAndPreservesCardMetadataOnDirectPreview()
    {
        var current = SettingsService.Instance.Current;
        string originalSource = current.OnlineVideoSearchSource;
        try
        {
            int suggestCalls = 0;
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(
                    url,
                    "ep42.mp3",
                    IsDirect: true,
                    FileExtension: "mp3",
                    AudioCodec: "mp3",
                    IsAudioOnly: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                youtubeSearcher: (_, _, _) => Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                [
                    new OnlineVideoSearchResult(
                        "https://cdn.example.com/audio/ep42.mp3",
                        "Ep 42 - Deep Dive",
                        "https://is5-ssl.mzstatic.com/art/600x600bb.jpg",
                        "42:10",
                        "Tech Talk Show",
                        IsAudioOnly: true)
                ]),
                searchThumbnailLoader: (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) =>
                {
                    suggestCalls++;
                    return Task.FromResult<IReadOnlyList<string>>(["should not run"]);
                },
                suggestDebounce: TimeSpan.Zero);

            vm.SelectSearchSource(OnlineVideoSearchSource.Podcasts);
            Assert.True(vm.IsPodcastsSource);
            Assert.Contains("podcast", vm.SearchPlaceholder, StringComparison.OrdinalIgnoreCase);

            vm.InputUrl = "tech talk";
            await Task.Delay(30);
            Assert.Equal(0, suggestCalls);

            await vm.SearchAsync();
            Assert.Single(vm.SearchResults);

            var previewReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.Preview) && vm.Preview is not null) previewReady.TrySetResult();
            };

            vm.SelectCard(vm.SearchResults[0]);
            await previewReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.NotNull(vm.Preview);
            Assert.Equal("Ep 42 - Deep Dive", vm.Preview!.Title);
            Assert.Equal("Tech Talk Show", vm.Preview.Channel);
            Assert.Equal("https://is5-ssl.mzstatic.com/art/600x600bb.jpg", vm.Preview.ThumbnailUrl);
            Assert.Equal("42:10", vm.Preview.Duration);
            Assert.True(vm.Preview.IsAudioOnly);
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task OpenPodcastShowAsync_LoadsEpisodesAndGoBackRestoresSearchResults()
    {
        var current = SettingsService.Instance.Current;
        string originalSource = current.OnlineVideoSearchSource;
        try
        {
            long lookedUpId = 0;
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "direct", IsDirect: true, IsAudioOnly: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                youtubeSearcher: (_, _, _) => Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                [
                    new OnlineVideoSearchResult(
                        "https://cdn.example.com/hannibal-3.mp3",
                        "Hannibal: The Invasion of Italy (Part 3)",
                        "https://is5-ssl.mzstatic.com/art/600x600bb.jpg",
                        "56:28",
                        "The Rest Is History",
                        IsAudioOnly: true,
                        PodcastCollectionId: 1537788786)
                ]),
                searchThumbnailLoader: (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                suggestDebounce: TimeSpan.Zero,
                podcastShowLookup: (id, _) =>
                {
                    lookedUpId = id;
                    return Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                    [
                        new OnlineVideoSearchResult("https://cdn.example.com/ep1.mp3", "Dickens (Part 4)", Channel: "The Rest Is History", IsAudioOnly: true, PodcastCollectionId: 1537788786),
                        new OnlineVideoSearchResult("https://cdn.example.com/ep2.mp3", "Cuba and JFK", Channel: "The Rest Is History", IsAudioOnly: true, PodcastCollectionId: 1537788786)
                    ]);
                });

            vm.SelectSearchSource(OnlineVideoSearchSource.Podcasts);
            vm.InputUrl = "hannibal";
            await vm.SearchAsync();

            OnlineVideoCardItem initial = Assert.Single(vm.SearchResults);
            Assert.True(initial.HasPodcastShowLink);
            Assert.False(vm.CanGoBackFromShow);

            await vm.OpenPodcastShowAsync(initial);

            Assert.Equal(1537788786, lookedUpId);
            Assert.True(vm.CanGoBackFromShow);
            Assert.Equal("The Rest Is History", vm.GridHeading);
            Assert.Equal(2, vm.SearchResults.Count);
            Assert.Equal("Dickens (Part 4)", vm.SearchResults[0].Title);
            Assert.False(vm.SearchResults[0].HasPodcastShowLink);

            vm.GoBackFromPodcastShow();

            Assert.False(vm.CanGoBackFromShow);
            Assert.Equal("Results", vm.GridHeading);
            OnlineVideoCardItem restored = Assert.Single(vm.SearchResults);
            Assert.Equal("Hannibal: The Invasion of Italy (Part 3)", restored.Title);
            Assert.True(restored.HasPodcastShowLink);
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SearchAsync_ApplePodcastLinks_LoadsShowOpensEpisodeAndReportsUnavailable()
    {
        var current = SettingsService.Instance.Current;
        string originalSource = current.OnlineVideoSearchSource;
        try
        {
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "ep.mp3", IsDirect: true, FileExtension: "mp3", AudioCodec: "mp3", IsAudioOnly: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                searchThumbnailLoader: (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                suggestDebounce: TimeSpan.Zero,
                podcastShowLookup: (id, _) => Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                    id == 6785840595
                        ? []
                        : [
                            new OnlineVideoSearchResult("https://cdn.example.com/ep1.mp3", "Episode 1", "https://is5-ssl.mzstatic.com/art/600x600bb.jpg", "40:00", "The Rest Is History", IsAudioOnly: true, PodcastCollectionId: id, PodcastEpisodeId: 1001),
                            new OnlineVideoSearchResult("https://cdn.example.com/ep2.mp3", "Episode 2", "https://is5-ssl.mzstatic.com/art/600x600bb.jpg", "50:00", "The Rest Is History", IsAudioOnly: true, PodcastCollectionId: id, PodcastEpisodeId: 1002)
                        ]));

            // Works even when source dropdown is still YouTube.
            vm.SelectSearchSource(OnlineVideoSearchSource.YouTube);

            // Show link loads all episodes into the grid without a Back button.
            vm.InputUrl = "https://podcasts.apple.com/in/podcast/the-rest-is-history/id1537788786";
            await vm.SearchAsync();
            Assert.True(vm.IsShowingSearchResults);
            Assert.False(vm.CanGoBackFromShow);
            Assert.Equal("The Rest Is History", vm.GridHeading);
            Assert.Equal(2, vm.SearchResults.Count);

            // Single episode link jumps straight to audio-art preview with episode metadata.
            vm.InputUrl = "https://podcasts.apple.com/in/podcast/the-rest-is-history/id1537788786?i=1002";
            await vm.SearchAsync();
            Assert.NotNull(vm.Preview);
            Assert.Equal("Episode 2", vm.Preview!.Title);
            Assert.Equal("The Rest Is History", vm.Preview.Channel);
            Assert.Equal("50:00", vm.Preview.Duration);
            Assert.True(vm.Preview.IsAudioOnly);

            // Locked / subscriber-only link shows clear error message.
            vm.InputUrl = "https://podcasts.apple.com/in/podcast/hannibal/id6785840595";
            await vm.SearchAsync();
            Assert.Null(vm.Preview);
            Assert.False(vm.IsShowingSearchResults);
            Assert.Equal("This Apple Podcasts link is unavailable or subscriber-only.", vm.ErrorText);
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void SearchFilterTabs_FollowSourceAndShowOnlyWhenSearchingWithMultipleModes()
    {
        var current = SettingsService.Instance.Current;
        string originalSource = current.OnlineVideoSearchSource;
        try
        {
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "t", IsDirect: true)));

            vm.SelectSearchSource(OnlineVideoSearchSource.YouTube);
            Assert.Equal(["Videos", "Live", "4K", "Long", "Playlists", "Channels"], vm.SearchFilterTabs.Select(t => t.Label));
            Assert.False(vm.ShowSearchFilterTabs);

            vm.SelectSearchSource(OnlineVideoSearchSource.Twitch);
            Assert.Empty(vm.SearchFilterTabs);

            vm.SelectSearchSource(OnlineVideoSearchSource.Podcasts);
            Assert.Equal(["Episodes", "Shows"], vm.SearchFilterTabs.Select(t => t.Label));

            vm.SelectSearchSource(OnlineVideoSearchSource.SoundCloud);
            Assert.Equal(["Tracks", "Albums", "Playlists"], vm.SearchFilterTabs.Select(t => t.Label));

            vm.SelectSearchSource(OnlineVideoSearchSource.Bandcamp);
            Assert.Equal(["Tracks", "Albums", "Artists"], vm.SearchFilterTabs.Select(t => t.Label));

            vm.SelectSearchSource(OnlineVideoSearchSource.YouTubeMusic);
            Assert.Equal(["Songs", "Videos", "Albums", "Playlists", "Episodes", "Podcasts"], vm.SearchFilterTabs.Select(t => t.Label));

            vm.SelectSearchSource(OnlineVideoSearchSource.Bilibili);
            Assert.Equal(["Videos", "Live"], vm.SearchFilterTabs.Select(t => t.Label));

            vm.SelectSearchSource(OnlineVideoSearchSource.Kick);
            Assert.Equal(["Channel", "Clips"], vm.SearchFilterTabs.Select(t => t.Label));
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task OpenContainerAsync_ExpandsItemsAndGoBackRestoresSearchResults()
    {
        var current = SettingsService.Instance.Current;
        string originalSource = current.OnlineVideoSearchSource;
        try
        {
            string? browsedUrl = null;
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "t", IsDirect: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                youtubeSearcher: (_, _, _) => Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                [
                    new OnlineVideoSearchResult(
                        "https://www.youtube.com/playlist?list=PL123",
                        "Lofi Beats",
                        Channel: "ChilledCow",
                        ViewCount: "12 videos",
                        IsContainer: true)
                ]),
                searchThumbnailLoader: (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                suggestDebounce: TimeSpan.Zero,
                browseLookup: (url, _) =>
                {
                    browsedUrl = url;
                    return Task.FromResult<IReadOnlyList<OnlineVideoSearchResult>>(
                    [
                        new OnlineVideoSearchResult("https://www.youtube.com/watch?v=vid1", "Track 1", Duration: "3:10", Channel: "ChilledCow")
                    ]);
                });

            vm.SelectSearchSource(OnlineVideoSearchSource.YouTube);
            vm.InputUrl = "lofi";
            await vm.SearchAsync();

            OnlineVideoCardItem container = Assert.Single(vm.SearchResults);
            Assert.True(container.IsContainer);
            Assert.False(vm.CanGoBackFromShow);

            await vm.OpenContainerAsync(container);

            Assert.Equal("https://www.youtube.com/playlist?list=PL123", browsedUrl);
            Assert.True(vm.CanGoBackFromShow);
            Assert.False(vm.ShowSearchFilterTabs);
            Assert.Equal("Lofi Beats", vm.GridHeading);
            OnlineVideoCardItem track = Assert.Single(vm.SearchResults);
            Assert.Equal("Track 1", track.Title);
            Assert.False(track.IsContainer);

            vm.GoBackFromPodcastShow();

            Assert.False(vm.CanGoBackFromShow);
            Assert.True(vm.ShowSearchFilterTabs);
            Assert.Equal("Lofi Beats", Assert.Single(vm.SearchResults).Title);
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task History_DeduplicatesCanonicalYouTubeUrls_AndMatchesActiveAcrossVariants()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "OnlineVideo";
            current.OnlineVideoUrl = "https://youtu.be/AbCdEf12345?si=tracking123";
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://www.youtube.com/watch?v=AbCdEf12345&t=42s", "JRE #2478"),
                new OnlineVideoHistoryItem("https://music.youtube.com/watch?v=AbCdEf12345&list=RD123", "JRE #2478 Music"),
                new OnlineVideoHistoryItem("https://www.youtube.com/watch?v=OtherVid999", "Other Video")
            ];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "JRE #2478 Updated", IsDirect: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null));

            Assert.Equal(2, vm.HistoryItems.Count);
            Assert.Equal("JRE #2478", vm.HistoryItems[0].Title);
            Assert.True(vm.HistoryItems[0].IsActive);
            Assert.False(vm.HistoryItems[1].IsActive);

            // Re-adding via short link replaces existing canonical entry in both UI and settings
            vm.InputUrl = "https://youtu.be/AbCdEf12345?t=10";
            await vm.SearchAsync();
            vm.AddPreview();

            Assert.Equal(2, vm.HistoryItems.Count);
            Assert.Equal("JRE #2478 Updated", vm.HistoryItems[0].Title);
            Assert.Equal(2, current.OnlineVideoHistory.Count);

            // RemoveCard removes canonical match even when settings holds another URL variant
            vm.RemoveCard(vm.HistoryItems[0]);
            Assert.Single(vm.HistoryItems);
            Assert.Single(current.OnlineVideoHistory);
            Assert.Null(current.OnlineVideoUrl);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public void RecentFilterTabs_FiltersOnlyPresentCategories_FallsBackToAll_AndClearAllEmptiesHistory()
    {
        var current = SettingsService.Instance.Current;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://www.youtube.com/watch?v=vid1", "4K Alps"),
                new OnlineVideoHistoryItem("https://music.youtube.com/watch?v=aud1", "Prison Song", IsAudioOnly: true),
                new OnlineVideoHistoryItem("https://www.twitch.tv/live1", "Live Stream", IsLive: true),
                new OnlineVideoHistoryItem("https://podcasts.apple.com/us/podcast/show/id123?i=456", "Episode 1", IsAudioOnly: true)
            ];

            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "x", IsDirect: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null));

            Assert.True(vm.ShowRecentFilterTabs);
            Assert.False(vm.ShowGridHeadingText);
            Assert.Equal(["All", "Video", "Audio", "Live", "Podcasts"], vm.RecentFilterTabs.Select(t => t.Label));

            vm.SelectedRecentFilterTab = vm.RecentFilterTabs.Single(t => t.Filter == RecentMediaFilter.Live);
            Assert.Single(vm.FilteredHistoryItems);
            Assert.Equal("Live Stream", vm.FilteredHistoryItems[0].Title);

            // Removing last Live item drops Live tab and falls back to All
            vm.RemoveCard(vm.FilteredHistoryItems[0]);
            Assert.Equal(RecentMediaFilter.All, vm.SelectedRecentFilterTab!.Filter);
            Assert.Equal(["All", "Video", "Audio", "Podcasts"], vm.RecentFilterTabs.Select(t => t.Label));
            Assert.Equal(3, vm.FilteredHistoryItems.Count);

            // ClearAllHistory empties UI and persisted history
            vm.ClearAllHistory();
            Assert.Empty(vm.HistoryItems);
            Assert.Empty(vm.FilteredHistoryItems);
            Assert.Empty(current.OnlineVideoHistory);
            Assert.False(vm.ShowClearAllHistoryButton);
            Assert.True(vm.ShowEmptyState);
        }
        finally
        {
            current.OnlineVideoHistory = originalHistory;
            SettingsService.Instance.Save();
        }
    }

    [Fact]
    public async Task SelectSearchSource_AutoReSearchesNonUrlQuery_AndSkipsBlankOrDirectUrls()
    {
        var current = SettingsService.Instance.Current;
        string? originalSource = current.OnlineVideoSearchSource;

        try
        {
            var calls = new List<(string Query, OnlineVideoSearchSource Source)>();
            var tcs = new TaskCompletionSource();
            using var vm = new OnlineVideoDialogViewModel(
                SettingsService.Instance,
                (url, _, _, _) => Task.FromResult(new OnlineVideoResolution(url, "x", IsDirect: true)),
                (_, _, _) => Task.FromResult<BitmapImage?>(null),
                (_, _) => Task.FromResult<BitmapImage?>(null),
                searchThumbnailLoader: (_, _) => Task.FromResult<BitmapImage?>(null),
                suggester: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                suggestDebounce: TimeSpan.Zero,
                streamSearcher: (q, s, _) =>
                {
                    calls.Add((q, s));
                    tcs.TrySetResult();
                    return ToAsyncEnumerable([new OnlineVideoSearchResult("https://soundcloud.com/a/b", "Track", IsAudioOnly: true)]);
                });

            // Blank query does not trigger search on source change
            vm.SelectSearchSource(OnlineVideoSearchSource.YouTube);
            Assert.Empty(calls);

            // Direct URL does not trigger search on source change
            vm.InputUrl = "https://www.youtube.com/watch?v=abc123";
            vm.SelectSearchSource(OnlineVideoSearchSource.SoundCloud);
            await Task.Delay(50);
            Assert.Empty(calls);

            // Plain query triggers auto re-search when switching source
            vm.InputUrl = "ambient synth";
            vm.SelectSearchSource(OnlineVideoSearchSource.YouTubeMusic);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(calls);
            Assert.Equal(("ambient synth", OnlineVideoSearchSource.YouTubeMusic), calls[0]);
        }
        finally
        {
            current.OnlineVideoSearchSource = originalSource;
            SettingsService.Instance.Save();
        }
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (T item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private static BitmapImage CreateFrozenTestBitmap()
    {
        var pixel = new byte[] { 255, 255, 255, 255 };
        var source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixel, 4);
        using var ms = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
