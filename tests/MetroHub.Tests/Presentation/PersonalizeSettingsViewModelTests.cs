using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Views.Settings.Pages;
using MetroHub.Presentation.Views.Settings.ViewModels;
using Xunit;

namespace MetroHub.Tests;

public class PersonalizeSettingsViewModelTests
{
    [Fact]
    public void PersonalizeSettingsViewModel_InitializesSelectedTileCornerFromSettings()
    {
        var current = SettingsService.Instance.Current;
        int originalRadius = current.TileCornerRadius;

        try
        {
            current.TileCornerRadius = 8;
            var vm = new PersonalizeSettingsViewModel();

            Assert.Equal(4, vm.TileCornerOptions.Count);
            Assert.Equal("Rounded", vm.SelectedTileCorner.Label);
            Assert.Equal(8, vm.SelectedTileCorner.Radius);
        }
        finally
        {
            current.TileCornerRadius = originalRadius;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_UnknownSavedRadius_FallsBackToSubtle()
    {
        var current = SettingsService.Instance.Current;
        int originalRadius = current.TileCornerRadius;

        try
        {
            current.TileCornerRadius = 99;
            var vm = new PersonalizeSettingsViewModel();

            Assert.Equal("Subtle", vm.SelectedTileCorner.Label);
            Assert.Equal(2, vm.SelectedTileCorner.Radius);
        }
        finally
        {
            current.TileCornerRadius = originalRadius;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_ChangingSelectedTileCorner_UpdatesSettingsAndNotifies()
    {
        var current = SettingsService.Instance.Current;
        int originalRadius = current.TileCornerRadius;
        string? changedProperty = null;
        void OnSettingChanged(string prop) => changedProperty = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.TileCornerRadius = 2;
            var vm = new PersonalizeSettingsViewModel();

            vm.SelectedTileCorner = new TileCornerOption("Medium", 4);

            Assert.Equal(4, current.TileCornerRadius);
            Assert.Equal(nameof(AppSettings.TileCornerRadius), changedProperty);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.TileCornerRadius = originalRadius;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_HoverGlowToggles_InitializeAndNotify()
    {
        var current = SettingsService.Instance.Current;
        bool originalTileGlow = current.EnableTileHoverGlow;
        bool originalWidgetGlow = current.EnableWidgetHoverGlow;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.EnableTileHoverGlow = false;
            current.EnableWidgetHoverGlow = true;

            var vm = new PersonalizeSettingsViewModel();
            Assert.False(vm.EnableTileHoverGlow);
            Assert.True(vm.EnableWidgetHoverGlow);

            vm.EnableTileHoverGlow = true;
            Assert.True(current.EnableTileHoverGlow);
            Assert.Equal("EnableTileHoverGlow", lastChanged);

            vm.EnableWidgetHoverGlow = false;
            Assert.False(current.EnableWidgetHoverGlow);
            Assert.Equal("EnableWidgetHoverGlow", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.EnableTileHoverGlow = originalTileGlow;
            current.EnableWidgetHoverGlow = originalWidgetGlow;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_DefaultColourfulTiles_InitializesAndNotifies()
    {
        var current = SettingsService.Instance.Current;
        bool original = current.DefaultColourfulTiles;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.DefaultColourfulTiles = true;
            var vm = new PersonalizeSettingsViewModel();
            Assert.True(vm.DefaultColourfulTiles);

            vm.DefaultColourfulTiles = false;
            Assert.False(current.DefaultColourfulTiles);
            Assert.Equal("DefaultColourfulTiles", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.DefaultColourfulTiles = original;
        }
    }

    [Theory]
    [InlineData("Default", false, false)]
    [InlineData("Default", true, true)]
    [InlineData("Glass", true, false)]
    [InlineData("Colourful", false, true)]
    public void TileControl_ResolveIsColourful_RespectsDefaultAndOverrides(
        string tileStyle, bool defaultColourful, bool expected)
    {
        bool actual = MetroHub.Presentation.Controls.TileControl.ResolveIsColourful(tileStyle, defaultColourful);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PersonalizeSettingsViewModel_BackdropMode_UpdatesSourceFlagsAndSettings()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string originalEffect = current.WallpaperEffect;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.BackdropType = "Mica";
            current.WallpaperEffect = "Meadow";
            var vm = new PersonalizeSettingsViewModel();

            Assert.Equal("Mica", vm.SelectedBackdropMode.BackdropType);
            Assert.False(vm.IsCustomWallpaperMode);
            Assert.False(vm.IsLiveShaderMode);
            Assert.Equal("Meadow_Dynamic", vm.SelectedShaderPreset.Id);

            vm.SelectedBackdropMode = new MetroHub.Presentation.Controllers.BackdropModeOption("LiveShader", "Live Shader");
            Assert.Equal("LiveShader", current.BackdropType);
            Assert.Equal("BackdropType", lastChanged);
            Assert.True(vm.IsLiveShaderMode);
            Assert.False(vm.IsCustomWallpaperMode);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.WallpaperEffect = originalEffect;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_DimmingPresetsAndAcrylicTint_UpdateActiveOpacityAndNotify()
    {
        var current = SettingsService.Instance.Current;
        string originalPreset = current.WallpaperDimPreset;
        double originalDim = current.WallpaperDimOpacity;
        double originalLight = current.WallpaperDimLight;
        double originalBalanced = current.WallpaperDimBalanced;
        double originalHeavy = current.WallpaperDimHeavy;
        double originalAcrylic = current.AcrylicOpacity;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.WallpaperDimPreset = "Balanced";
            current.WallpaperDimLight = 0.40;
            current.WallpaperDimBalanced = 0.65;
            current.WallpaperDimHeavy = 0.90;
            current.AcrylicOpacity = 0.85;

            var vm = new PersonalizeSettingsViewModel();
            Assert.Equal("Balanced", vm.SelectedDimPreset.Id);
            Assert.Equal("40%", vm.DimLightText);
            Assert.Equal("65%", vm.DimMediumText);
            Assert.Equal("90%", vm.DimHeavyText);
            Assert.Equal("85%", vm.AcrylicOpacityText);

            // Editing active preset (Medium) updates both WallpaperDimBalanced and active WallpaperDimOpacity
            vm.DimMediumPercent = 75;
            Assert.Equal(0.75, current.WallpaperDimBalanced, 2);
            Assert.Equal(0.75, current.WallpaperDimOpacity, 2);
            Assert.Equal("WallpaperDimOpacity", lastChanged);

            // Editing inactive preset (Light) updates WallpaperDimLight without overwriting active WallpaperDimOpacity
            vm.DimLightPercent = 35;
            Assert.Equal(0.35, current.WallpaperDimLight, 2);
            Assert.Equal(0.75, current.WallpaperDimOpacity, 2);

            // Switching active preset applies its custom opacity
            vm.SelectedDimPreset = new MetroHub.Presentation.Controllers.WallpaperDimPresetOption("Light", "Light");
            Assert.Equal("Light", current.WallpaperDimPreset);
            Assert.Equal(0.35, current.WallpaperDimOpacity, 2);

            // Adjusting Acrylic tint updates AcrylicOpacity and notifies
            vm.AcrylicOpacityPercent = 55;
            Assert.Equal(0.55, current.AcrylicOpacity, 2);
            Assert.Equal("55%", vm.AcrylicOpacityText);
            Assert.Equal("AcrylicOpacity", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.WallpaperDimPreset = originalPreset;
            current.WallpaperDimOpacity = originalDim;
            current.WallpaperDimLight = originalLight;
            current.WallpaperDimBalanced = originalBalanced;
            current.WallpaperDimHeavy = originalHeavy;
            current.AcrylicOpacity = originalAcrylic;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_WallpaperOptionsAndCustomPath_UpdateSettingsAndNotify()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalPath = current.CustomWallpaperPath;
        string originalEffect = current.WallpaperEffect;
        bool originalParallax = current.WallpaperParallax;
        string originalOverlay = current.WallpaperOverlayEffect;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.BackdropType = "Acrylic";
            current.CustomWallpaperPath = null;
            current.WallpaperEffect = "Starfield";
            current.WallpaperOverlayEffect = "None";
            var vm = new PersonalizeSettingsViewModel();
            Assert.Equal("No file selected", vm.CustomWallpaperDisplayName);

            vm.SetCustomWallpaperPath(@"C:\Wallpapers\horizon.mp4");
            Assert.Equal("Wallpaper", current.BackdropType);
            Assert.Equal(@"C:\Wallpapers\horizon.mp4", current.CustomWallpaperPath);
            Assert.Equal("horizon.mp4", vm.CustomWallpaperDisplayName);
            Assert.True(vm.IsCustomWallpaperMode);
            Assert.Equal("BackdropType", lastChanged);

            vm.SelectedShaderPreset = new MetroHub.Presentation.Controllers.BackdropShaderPreset("DeepSpace", "Deep Space");
            Assert.Equal("DeepSpace", current.WallpaperEffect);
            Assert.Equal("WallpaperEffect", lastChanged);

            vm.WallpaperParallax = !vm.WallpaperParallax;
            Assert.Equal(vm.WallpaperParallax, current.WallpaperParallax);
            Assert.Equal("WallpaperParallax", lastChanged);

            vm.SelectedOverlayEffect = new MetroHub.Presentation.Controllers.WallpaperOverlayOption("RainyGlass", "Rainy Glass");
            Assert.Equal("RainyGlass", current.WallpaperOverlayEffect);
            Assert.Equal("WallpaperOverlayEffect", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.CustomWallpaperPath = originalPath;
            current.WallpaperEffect = originalEffect;
            current.WallpaperParallax = originalParallax;
            current.WallpaperOverlayEffect = originalOverlay;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_EdgeHighlight_InitializesFallsBackAndNotifies()
    {
        var current = SettingsService.Instance.Current;
        string originalStyle = current.EdgeHighlightStyle;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.EdgeHighlightStyle = "Unknown";
            var fallbackVm = new PersonalizeSettingsViewModel();
            Assert.Equal("White", fallbackVm.SelectedEdgeHighlight.Id);

            current.EdgeHighlightStyle = "SystemAccent";
            var vm = new PersonalizeSettingsViewModel();
            Assert.Equal("System Accent", vm.SelectedEdgeHighlight.Label);

            vm.SelectedEdgeHighlight = new EdgeHighlightOption("White", "White");
            Assert.Equal("White", current.EdgeHighlightStyle);
            Assert.Equal("EdgeHighlightStyle", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.EdgeHighlightStyle = originalStyle;
        }
    }

    [Fact]
    public void TileControl_ResolveEdgeHighlightColors_ReturnsWhiteOrSystemAccent()
    {
        var accent = System.Windows.Media.Color.FromRgb(0x4C, 0xC2, 0xFF);

        var (whitePrimary, whiteSecondary) = MetroHub.Presentation.Controls.TileControl.ResolveEdgeHighlightColors("White", accent);
        Assert.Equal(System.Windows.Media.Colors.White, whitePrimary);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF), whiteSecondary);

        var (accentPrimary, accentSecondary) = MetroHub.Presentation.Controls.TileControl.ResolveEdgeHighlightColors("SystemAccent", accent);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF), accentPrimary);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0x60, 0x4C, 0xC2, 0xFF), accentSecondary);
    }

    [Fact]
    public void PersonalizeSettingsViewModel_SlideshowSettings_InitializeUpdateAndNotify()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalFolder = current.SlideshowFolderPath;
        bool originalSubfolders = current.SlideshowIncludeSubfolders;
        int originalInterval = current.SlideshowIntervalMinutes;
        bool originalShuffle = current.SlideshowShuffle;
        string? originalCurrent = current.SlideshowCurrentPath;
        System.DateTime? originalLastChanged = current.SlideshowLastChangedUtc;

        var notified = new System.Collections.Generic.List<string>();
        void OnSettingChanged(string prop) => notified.Add(prop);

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.BackdropType = "Mica";
            current.SlideshowFolderPath = null;
            current.SlideshowIncludeSubfolders = false;
            current.SlideshowIntervalMinutes = 999; // invalid -> should normalize to 30
            current.SlideshowShuffle = true;

            var vm = new PersonalizeSettingsViewModel();
            Assert.False(vm.IsSlideshowMode);
            Assert.False(vm.HasSlideshowFolder);
            Assert.Equal("No folder selected", vm.SlideshowFolderDisplayName);
            Assert.Equal("30 minutes", vm.SelectedSlideshowInterval.Label);

            vm.SetSlideshowFolderPath(@"C:\Pictures\Wallpapers\");
            Assert.True(vm.IsSlideshowMode);
            Assert.True(vm.HasSlideshowFolder);
            Assert.Equal("Wallpapers", vm.SlideshowFolderDisplayName);
            Assert.Equal("Slideshow", current.BackdropType);
            Assert.Equal(@"C:\Pictures\Wallpapers\", current.SlideshowFolderPath);

            vm.SlideshowIncludeSubfolders = true;
            vm.SelectedSlideshowInterval = new MetroHub.Presentation.Controllers.SlideshowIntervalOption(1440, "1 day");
            vm.SlideshowShuffle = false;

            Assert.True(current.SlideshowIncludeSubfolders);
            Assert.Equal(1440, current.SlideshowIntervalMinutes);
            Assert.False(current.SlideshowShuffle);
            Assert.Contains(nameof(AppSettings.BackdropType), notified);
            Assert.Contains(nameof(AppSettings.SlideshowIncludeSubfolders), notified);
            Assert.Contains(nameof(AppSettings.SlideshowIntervalMinutes), notified);
            Assert.Contains(nameof(AppSettings.SlideshowShuffle), notified);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.BackdropType = originalBackdrop;
            current.SlideshowFolderPath = originalFolder;
            current.SlideshowIncludeSubfolders = originalSubfolders;
            current.SlideshowIntervalMinutes = originalInterval;
            current.SlideshowShuffle = originalShuffle;
            current.SlideshowCurrentPath = originalCurrent;
            current.SlideshowLastChangedUtc = originalLastChanged;
        }
    }

    [Theory]
    [InlineData("Small", 1, 1)]
    [InlineData("Medium", 2, 2)]
    [InlineData("Wide", 4, 2)]
    [InlineData("Unknown", 2, 2)]
    [InlineData(null, 2, 2)]
    public void GridPlacementService_ResolveDefaultTileSpan_MapsKnownSizesAndFallsBackToMedium(string? sizeId, int expectedX, int expectedY)
    {
        var (spanX, spanY) = GridPlacementService.ResolveDefaultTileSpan(sizeId);
        Assert.Equal(expectedX, spanX);
        Assert.Equal(expectedY, spanY);
    }

    [Fact]
    public void PersonalizeSettingsViewModel_DefaultTileSize_InitializesFallsBackAndNotifies()
    {
        var current = SettingsService.Instance.Current;
        string originalSize = current.DefaultTileSize;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.DefaultTileSize = "Unknown";
            var fallbackVm = new PersonalizeSettingsViewModel();
            Assert.Equal("Medium", fallbackVm.SelectedDefaultTileSize.Id);
            Assert.Equal("Medium (2x2)", fallbackVm.SelectedDefaultTileSize.Label);

            fallbackVm.SelectedDefaultTileSize = new TileSizeOption("Wide", "Wide (4x2)");
            Assert.Equal("Wide", current.DefaultTileSize);
            Assert.Equal(nameof(AppSettings.DefaultTileSize), lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.DefaultTileSize = originalSize;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_OnlineVideoQuality_NormalizesInitializesAndPersists()
    {
        var current = SettingsService.Instance.Current;
        int originalHeight = current.OnlineVideoMaxHeight;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.OnlineVideoMaxHeight = 720; // unsupported -> normalizes to 1080
            using var fallbackVm = new PersonalizeSettingsViewModel();
            Assert.Equal(3, fallbackVm.OnlineVideoQualities.Count);
            Assert.Equal(1080, fallbackVm.SelectedOnlineVideoQuality.MaxHeight);
            Assert.Equal("1080p 60fps (Default)", fallbackVm.SelectedOnlineVideoQuality.Label);

            current.OnlineVideoMaxHeight = 1440;
            using var vm = new PersonalizeSettingsViewModel();
            Assert.Equal(1440, vm.SelectedOnlineVideoQuality.MaxHeight);
            Assert.Equal("2K (1440p)", vm.SelectedOnlineVideoQuality.Label);

            vm.SelectedOnlineVideoQuality = new OnlineVideoQualityOption(2160, "4K (2160p)");
            Assert.Equal(2160, current.OnlineVideoMaxHeight);
            Assert.Equal(nameof(AppSettings.OnlineVideoMaxHeight), lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.OnlineVideoMaxHeight = originalHeight;
        }
    }

    [Fact]
    public async Task PersonalizeSettingsViewModel_SearchOnlineVideo_DedupesPrependsUnlimitedHistoryAndSetsActive()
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
            current.OnlineVideoMaxHeight = 1440;
            current.OnlineVideoHistory = [];
            for (int i = 1; i <= 12; i++)
            {
                current.OnlineVideoHistory.Add(new OnlineVideoHistoryItem($"https://example.com/old/{i}", $"Old {i}"));
            }

            var resolveCalls = new List<(string Url, int Height)>();
            using var vm = new PersonalizeSettingsViewModel(
                SettingsService.Instance,
                (url, height, status, ct) =>
                {
                    resolveCalls.Add((url, height));
                    status?.Invoke("Loading...");
                    return Task.FromResult(new OnlineVideoResolution("https://stream.example.com/a.mp4", $"Title for {url}", IsDirect: false));
                });

            Assert.False(vm.IsOnlineVideoMode);
            Assert.True(vm.HasOnlineVideoHistory);
            Assert.Equal(12, vm.OnlineVideoHistory.Count);

            // Blank input does nothing
            vm.OnlineVideoInputUrl = "   ";
            await vm.SearchOnlineVideoAsync();
            Assert.Empty(resolveCalls);

            // First search transitions to OnlineVideo mode and prepends without trimming the 12 older items
            vm.OnlineVideoInputUrl = "  https://youtu.be/alpha  ";
            await vm.SearchOnlineVideoAsync();

            Assert.Single(resolveCalls);
            Assert.Equal(("https://youtu.be/alpha", 1440), resolveCalls[0]);
            Assert.Equal("OnlineVideo", current.BackdropType);
            Assert.Equal("https://youtu.be/alpha", current.OnlineVideoUrl);
            Assert.True(vm.IsOnlineVideoMode);
            Assert.Equal(string.Empty, vm.OnlineVideoInputUrl);
            Assert.Equal(string.Empty, vm.OnlineVideoStatusText);
            Assert.False(vm.HasOnlineVideoStatus);
            Assert.False(vm.HasOnlineVideoError);
            Assert.Equal(13, current.OnlineVideoHistory.Count);
            Assert.Equal(13, vm.OnlineVideoHistory.Count);
            Assert.Equal("https://youtu.be/alpha", vm.OnlineVideoHistory[0].Url);
            Assert.Equal("Title for https://youtu.be/alpha", vm.OnlineVideoHistory[0].Title);
            Assert.True(vm.OnlineVideoHistory[0].IsActive);
            Assert.False(vm.OnlineVideoHistory[1].IsActive);
            Assert.Contains(nameof(AppSettings.BackdropType), notified);

            // Second search moves new URL to top and flips IsActive off the first
            notified.Clear();
            vm.OnlineVideoInputUrl = "https://youtu.be/beta";
            await vm.SearchOnlineVideoAsync();

            Assert.Equal(14, vm.OnlineVideoHistory.Count);
            Assert.Equal("https://youtu.be/beta", vm.OnlineVideoHistory[0].Url);
            Assert.True(vm.OnlineVideoHistory[0].IsActive);
            Assert.Equal("https://youtu.be/alpha", vm.OnlineVideoHistory[1].Url);
            Assert.False(vm.OnlineVideoHistory[1].IsActive);
            Assert.Contains(nameof(AppSettings.OnlineVideoUrl), notified);

            // Re-searching alpha with different casing dedupes instead of growing history
            vm.OnlineVideoInputUrl = "HTTPS://YOUTU.BE/ALPHA";
            await vm.SearchOnlineVideoAsync();

            Assert.Equal(14, vm.OnlineVideoHistory.Count);
            Assert.Equal(14, current.OnlineVideoHistory.Count);
            Assert.Equal("HTTPS://YOUTU.BE/ALPHA", vm.OnlineVideoHistory[0].Url);
            Assert.True(vm.OnlineVideoHistory[0].IsActive);
            Assert.Equal("https://youtu.be/beta", vm.OnlineVideoHistory[1].Url);
            Assert.False(vm.OnlineVideoHistory[1].IsActive);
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
    public async Task PersonalizeSettingsViewModel_SearchOnlineVideo_FailureSetsErrorAndSupersedingSearchCancelsPrevious()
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
            int callIndex = 0;

            using var vm = new PersonalizeSettingsViewModel(
                SettingsService.Instance,
                async (url, _, _, ct) =>
                {
                    int index = Interlocked.Increment(ref callIndex);
                    if (index == 1)
                    {
                        using var reg = ct.Register(() => firstCanceled.TrySetResult(true));
                        firstStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }

                    if (url.Contains("fail", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Unsupported link");
                    }

                    return new OnlineVideoResolution("https://stream.example.com/ok.mp4", "Recovered", IsDirect: false);
                });

            vm.OnlineVideoInputUrl = "https://youtu.be/slow";
            Task firstTask = vm.SearchOnlineVideoAsync();
            await firstStarted.Task;
            Assert.True(vm.IsResolvingOnlineVideo);
            Assert.False(vm.IsNotResolvingOnlineVideo);

            // Second search cancels the first and fails cleanly with friendly message
            vm.OnlineVideoInputUrl = "https://youtu.be/fail";
            await vm.SearchOnlineVideoAsync();
            await firstTask;

            Assert.True(await firstCanceled.Task);
            Assert.False(vm.IsResolvingOnlineVideo);
            Assert.True(vm.IsNotResolvingOnlineVideo);
            Assert.True(vm.HasOnlineVideoError);
            Assert.True(vm.HasOnlineVideoStatus);
            Assert.Equal("Couldn't play that link. Check the URL and try again.", vm.OnlineVideoStatusText);
            Assert.Equal("https://existing.example.com/video.mp4", current.OnlineVideoUrl);
            Assert.Empty(vm.OnlineVideoHistory);

            // Subsequent valid search clears the error state
            vm.OnlineVideoInputUrl = "https://youtu.be/ok";
            await vm.SearchOnlineVideoAsync();
            Assert.False(vm.HasOnlineVideoError);
            Assert.False(vm.HasOnlineVideoStatus);
            Assert.Equal("https://youtu.be/ok", current.OnlineVideoUrl);
            Assert.Single(vm.OnlineVideoHistory);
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
    public async Task PersonalizeSettingsViewModel_CancelPendingOnlineVideoResolve_ResetsResolvingAndStatus()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var vm = new PersonalizeSettingsViewModel(
            SettingsService.Instance,
            async (_, _, _, ct) =>
            {
                using var reg = ct.Register(() => canceled.TrySetResult(true));
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new OnlineVideoResolution("https://stream.example.com/never.mp4", "Never", IsDirect: false);
            });

        vm.OnlineVideoInputUrl = "https://youtu.be/slow-unload";
        Task searchTask = vm.SearchOnlineVideoAsync();
        await started.Task;

        Assert.True(vm.IsResolvingOnlineVideo);
        Assert.True(vm.HasOnlineVideoStatus);

        vm.CancelPendingOnlineVideoResolve();

        Assert.False(vm.IsResolvingOnlineVideo);
        Assert.True(vm.IsNotResolvingOnlineVideo);
        Assert.False(vm.HasOnlineVideoStatus);
        Assert.Equal(string.Empty, vm.OnlineVideoStatusText);
        Assert.False(vm.HasOnlineVideoError);

        await searchTask;
        Assert.True(await canceled.Task);
        Assert.False(vm.IsResolvingOnlineVideo);
        Assert.False(vm.HasOnlineVideoStatus);
    }

    [Fact]
    public void PersonalizeSettingsViewModel_HistorySelectAndRemove_UpdatesActiveAndPreservesPlayingUrl()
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

            using var vm = new PersonalizeSettingsViewModel();
            Assert.True(vm.OnlineVideoHistory[0].IsActive);
            Assert.False(vm.OnlineVideoHistory[1].IsActive);

            // Selecting second row updates OnlineVideoUrl, BackdropType, and active flags
            vm.SelectHistoryItem(vm.OnlineVideoHistory[1]);
            Assert.Equal("https://youtu.be/second", current.OnlineVideoUrl);
            Assert.Equal("OnlineVideo", current.BackdropType);
            Assert.True(vm.IsOnlineVideoMode);
            Assert.False(vm.OnlineVideoHistory[0].IsActive);
            Assert.True(vm.OnlineVideoHistory[1].IsActive);
            Assert.Contains(nameof(AppSettings.BackdropType), notified);

            // Removing the active row deletes it from history while preserving OnlineVideoUrl
            notified.Clear();
            vm.RemoveHistoryItem(vm.OnlineVideoHistory[1]);
            Assert.Single(vm.OnlineVideoHistory);
            Assert.Single(current.OnlineVideoHistory);
            Assert.Equal("https://youtu.be/second", current.OnlineVideoUrl);
            Assert.Empty(notified);
            Assert.True(vm.HasOnlineVideoHistory);

            // Removing the remaining row updates HasOnlineVideoHistory
            vm.RemoveHistoryItem(vm.OnlineVideoHistory[0]);
            Assert.Empty(vm.OnlineVideoHistory);
            Assert.Empty(current.OnlineVideoHistory);
            Assert.False(vm.HasOnlineVideoHistory);
            Assert.Equal("https://youtu.be/second", current.OnlineVideoUrl);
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
    public void PersonalizePage_InitializesOnlineVideoControlsWithoutMissingResources()
    {
        WpfTestHost.RunSta(() =>
        {
            using var vm = new PersonalizeSettingsViewModel();
            var page = new PersonalizePage { DataContext = vm };
            page.Measure(new System.Windows.Size(700, 600));
            page.Arrange(new System.Windows.Rect(0, 0, 700, 600));
            page.UpdateLayout();
            Assert.NotNull(page.Content);
        });
    }
}
