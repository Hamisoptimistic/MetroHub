using System;
using System.Collections.Generic;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Views.Settings.Pages;
using MetroHub.Presentation.Views.Settings.ViewModels;
using Xunit;

namespace MetroHub.Tests;

[Collection("StorageTests")]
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
            current.OnlineVideoMaxHeight = 480; // unsupported -> normalizes to 1080
            var fallbackVm = new PersonalizeSettingsViewModel();
            Assert.Equal(4, fallbackVm.OnlineVideoQualities.Count);
            Assert.Equal(1080, fallbackVm.SelectedOnlineVideoQuality.MaxHeight);
            Assert.Equal("1080p", fallbackVm.SelectedOnlineVideoQuality.Label);

            current.OnlineVideoMaxHeight = 720;
            var vm720 = new PersonalizeSettingsViewModel();
            Assert.Equal(720, vm720.SelectedOnlineVideoQuality.MaxHeight);
            Assert.Equal("720p", vm720.SelectedOnlineVideoQuality.Label);

            current.OnlineVideoMaxHeight = 1440;
            var vm = new PersonalizeSettingsViewModel();
            Assert.Equal(1440, vm.SelectedOnlineVideoQuality.MaxHeight);
            Assert.Equal("2K", vm.SelectedOnlineVideoQuality.Label);

            vm.SelectedOnlineVideoQuality = new OnlineVideoQualityOption(2160, "4K");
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
    public void PersonalizeSettingsViewModel_ActiveOnlineVideoTitle_InitializesAndRefreshesFromSettings()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        var originalHistory = new List<OnlineVideoHistoryItem>(current.OnlineVideoHistory);

        try
        {
            current.BackdropType = "OnlineVideo";
            current.OnlineVideoUrl = null;
            current.OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://youtu.be/first", "First Video"),
                new OnlineVideoHistoryItem("https://youtu.be/second", "Second Video")
            ];

            var vm = new PersonalizeSettingsViewModel();
            Assert.True(vm.IsOnlineVideoMode);
            Assert.Equal("No video selected", vm.ActiveOnlineVideoTitle);

            current.OnlineVideoUrl = "HTTPS://YOUTU.BE/SECOND";
            vm.RefreshOnlineVideoSummary();
            Assert.Equal("Second Video", vm.ActiveOnlineVideoTitle);

            current.OnlineVideoUrl = "https://cdn.example.com/direct.mp4";
            vm.RefreshOnlineVideoSummary();
            Assert.Equal("https://cdn.example.com/direct.mp4", vm.ActiveOnlineVideoTitle);

            current.OnlineVideoUrl = null;
            vm.RefreshOnlineVideoSummary();
            Assert.Equal("No video selected", vm.ActiveOnlineVideoTitle);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
            current.OnlineVideoHistory = originalHistory;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_ShowMediaControlOverlay_DefaultsInitializesAndNotifies()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.ShowMediaControlOverlay);

        var current = SettingsService.Instance.Current;
        bool original = current.ShowMediaControlOverlay;
        string? lastChanged = null;
        void OnSettingChanged(string prop) => lastChanged = prop;

        SettingsService.Instance.SettingChanged += OnSettingChanged;
        try
        {
            current.ShowMediaControlOverlay = false;
            var vm = new PersonalizeSettingsViewModel();
            Assert.False(vm.ShowMediaControlOverlay);

            vm.ShowMediaControlOverlay = true;
            Assert.True(current.ShowMediaControlOverlay);
            Assert.Equal("ShowMediaControlOverlay", lastChanged);

            vm.ShowMediaControlOverlay = false;
            Assert.False(current.ShowMediaControlOverlay);
            Assert.Equal("ShowMediaControlOverlay", lastChanged);
        }
        finally
        {
            SettingsService.Instance.SettingChanged -= OnSettingChanged;
            current.ShowMediaControlOverlay = original;
        }
    }

    [Fact]
    public void PersonalizeSettingsViewModel_SelectOnlineVideo_RequestsPickerOnlyWhenUrlMissing()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;
        string? originalUrl = current.OnlineVideoUrl;
        int pickerRequests = 0;

        try
        {
            current.BackdropType = "Mica";
            current.OnlineVideoUrl = null;
            var vm = new PersonalizeSettingsViewModel();
            vm.OnlineVideoPickerRequested += () => pickerRequests++;

            vm.SelectedBackdropMode = new MetroHub.Presentation.Controllers.BackdropModeOption("OnlineVideo", "MetroTube");
            Assert.Equal(1, pickerRequests);
            Assert.Equal("Mica", current.BackdropType);

            vm.SyncBackdropModeFromSettings();
            Assert.Equal("Mica", vm.SelectedBackdropMode.BackdropType);

            current.OnlineVideoUrl = "https://www.youtube.com/watch?v=abc123";
            vm.SelectedBackdropMode = new MetroHub.Presentation.Controllers.BackdropModeOption("OnlineVideo", "MetroTube");
            Assert.Equal(1, pickerRequests);
            Assert.Equal("OnlineVideo", current.BackdropType);
        }
        finally
        {
            current.BackdropType = originalBackdrop;
            current.OnlineVideoUrl = originalUrl;
        }
    }

    [Fact]
    public void PersonalizePage_InitializesOnlineVideoControlsWithoutMissingResources()
    {
        var current = SettingsService.Instance.Current;
        string originalBackdrop = current.BackdropType;

        try
        {
            current.BackdropType = "OnlineVideo";
            WpfTestHost.RunSta(() =>
            {
                var vm = new PersonalizeSettingsViewModel();
                var page = new PersonalizePage { DataContext = vm };
                page.Measure(new System.Windows.Size(700, 600));
                page.Arrange(new System.Windows.Rect(0, 0, 700, 600));
                page.UpdateLayout();
                Assert.NotNull(page.Content);
            });
        }
        finally
        {
            current.BackdropType = originalBackdrop;
        }
    }
}
