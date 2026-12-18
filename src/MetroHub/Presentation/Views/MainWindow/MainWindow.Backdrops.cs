using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Shaders;
using MetroHub.Presentation.Themes;

namespace MetroHub;

public sealed partial class MainWindow
{
    private BackdropManager? _backdropManager;
    public BackdropManager BackdropManager => _backdropManager ??= new BackdropManager(
        this,
        () => Settings,
        RootGrid,
        CustomWallpaperHost,
        WallpaperImage,
        WallpaperVideo,
        WallpaperScrim,
        WallpaperTranslateTransform,
        WallpaperVideoTranslateTransform,
        ContentScrollViewer,
        ShowToast,
        UpdateBackdropMenuChecks,
        ShaderHost);

    private void OnBackdropMicaClick(object sender, RoutedEventArgs e) => SetBackdropType("Mica");
    private void OnBackdropAcrylicClick(object sender, RoutedEventArgs e) => SetBackdropType("Acrylic");
    private void OnBackdropDesktopWallpaperClick(object sender, RoutedEventArgs e) => SetBackdropType("DesktopWallpaper");
    private void OnBackdropBingDailyClick(object sender, RoutedEventArgs e) => SetBackdropType("BingDaily");
    private void OnBackdropSpotlightDailyClick(object sender, RoutedEventArgs e) => SetBackdropType("SpotlightDaily");

    private void OnBackdropSlideshowClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Settings.SlideshowFolderPath) && Directory.Exists(Settings.SlideshowFolderPath))
        {
            SetBackdropType("Slideshow");
            return;
        }

        RunBackdropPickerDialog(() =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select Slideshow Picture Folder" };
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

            Settings.SlideshowFolderPath = dialog.FolderName;
            Settings.SlideshowCurrentPath = null;
            Settings.SlideshowLastChangedUtc = null;
            WallpaperSlideshowService.Instance.Invalidate();
            SetBackdropType("Slideshow");
        }, "MainWindow.SelectSlideshowFolder");
    }

    private void OnBackdropNextSlideClick(object sender, RoutedEventArgs e) => BackdropManager.AdvanceSlideshow();

    private void OnBackdropOnlineVideoClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Settings.OnlineVideoUrl))
        {
            SetBackdropType("OnlineVideo");
            return;
        }

        UpdateBackdropMenuChecks();
        OpenSettingsWindow("Personalize");
    }

    private void SetBackdropType(string backdropType)
    {
        Settings.BackdropType = backdropType;
        SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.BackdropType));
    }

    private void OnBackdropCustomImageClick(object sender, RoutedEventArgs e)
    {
        RunBackdropPickerDialog(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Custom Picture",
                Filter = "Image Files (*.jpg;*.jpeg;*.png;*.bmp;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.webp|All Files (*.*)|*.*"
            };

            if (dialog.ShowDialog() == true)
            {
                Settings.CustomWallpaperPath = dialog.FileName;
                SetBackdropType("Wallpaper");
            }
        }, "MainWindow.SelectCustomPicture");
    }

    private void RunBackdropPickerDialog(Action action, string logContext)
    {
        IsDialogOpen = true;
        try { action(); }
        catch (Exception ex) { Safe.Log(ex, logContext); }
        finally { IsDialogOpen = false; Activate(); }
    }

    private void OnWallpaperDimLightClick(object sender, RoutedEventArgs e) => SetWallpaperDimPreset("Light");
    private void OnWallpaperDimBalancedClick(object sender, RoutedEventArgs e) => SetWallpaperDimPreset("Balanced");
    private void OnWallpaperDimHeavyClick(object sender, RoutedEventArgs e) => SetWallpaperDimPreset("Heavy");

    private void SetWallpaperDimPreset(string preset)
    {
        string normalized = BackdropCatalog.NormalizeDimPreset(preset);
        Settings.WallpaperDimPreset = normalized;
        Settings.WallpaperDimOpacity = BackdropCatalog.GetDimOpacity(Settings, normalized);
        SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.WallpaperDimOpacity));
    }

    private void SetLiveWallpaper(string shaderName)
    {
        Settings.WallpaperEffect = shaderName;
        Settings.BackdropType = "LiveShader";
        SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.BackdropType));
    }

    private void OnLiveStarfieldClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Starfield");
    private void OnLiveDeepSpaceClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("DeepSpace");
    private void OnLiveCyberTunnelClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("CyberTunnel");
    private void OnLiveFluidWavesClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("FluidWaves");
    private void OnLiveNeonClockClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("NeonClock");
    private void OnLiveCircuitClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Circuit");
    private void OnLiveEtherClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Ether");
    private void OnLiveSmokeFogClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("SmokeFog");
    private void OnLiveKalisetClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Kaliset");
    private void OnLiveKoiPondClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("KoiPond");
    private void OnLiveInkClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Ink");
    private void OnLiveWaterCausticsClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("WaterCaustics");
    private void OnLivePlasmaClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Plasma");
    private void OnLiveAutumnLeavesClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("AutumnLeaves");
    private void OnLivePebblesRoseClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Rose");
    private void OnLivePebblesAmberClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Amber");
    private void OnLivePebblesIceClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Ice");
    private void OnLivePebblesObsidianClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Obsidian");
    private void OnLivePebblesRerankClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Rerank");
    private void OnLivePebblesTranslateClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Pebbles_Translate");
    private void OnLiveSpectrumNorthSmallClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Spectrum_NorthSmall");
    private void OnLiveSpectrumPrismClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Spectrum_Prism");
    private void OnLiveSpectrumSunsetClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Spectrum_Sunset");
    private void OnLiveMeadowDynamicClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Dynamic");
    private void OnLiveMeadowSummerClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Summer");
    private void OnLiveMeadowCottageClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Cottage");
    private void OnLiveMeadowPaleBlueClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_PaleBlue");
    private void OnLiveMeadowLonelyClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Lonely");
    private void OnLiveMeadowNightClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Night");
    private void OnLiveMeadowMonoClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Meadow_Mono");
    private void OnLiveEarthRealtimeClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Earth_Realtime");
    private void OnLiveEarthCinematicClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Earth_Cinematic");
    private void OnLiveMarsClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Mars");
    private void OnLiveJupiterClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Jupiter");
    private void OnLiveVenusClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Venus");
    private void OnLiveMercuryClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Mercury");
    private void OnLiveMoonClick(object sender, RoutedEventArgs e) => SetLiveWallpaper("Moon");

    private void OnLiveCustomVideoClick(object sender, RoutedEventArgs e)
    {
        IsDialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Custom Video",
                Filter = "Video Files (*.mp4;*.webm;*.mkv;*.mov)|*.mp4;*.webm;*.mkv;*.mov|All Files (*.*)|*.*"
            };

            if (dialog.ShowDialog() == true)
            {
                Settings.CustomWallpaperPath = dialog.FileName;
                Settings.BackdropType = "Wallpaper";
                SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.BackdropType));
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MainWindow.SelectCustomVideo");
        }
        finally
        {
            IsDialogOpen = false;
            Activate();
        }
    }

    private void OnParallaxEnabledClick(object sender, RoutedEventArgs e) => SetWallpaperParallax(true);
    private void OnParallaxDisabledClick(object sender, RoutedEventArgs e) => SetWallpaperParallax(false);

    private void SetWallpaperParallax(bool enabled)
    {
        Settings.WallpaperParallax = enabled;
        SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.WallpaperParallax));
    }

    private void OnWallpaperEffectNoneClick(object sender, RoutedEventArgs e) => SetWallpaperOverlayEffect("None");
    private void OnWallpaperEffectRainyGlassClick(object sender, RoutedEventArgs e) => SetWallpaperOverlayEffect("RainyGlass");

    private void SetWallpaperOverlayEffect(string effectName)
    {
        Settings.WallpaperOverlayEffect = effectName;
        SettingsService.Instance.NotifyChanged(nameof(Core.Models.AppSettings.WallpaperOverlayEffect));
    }

    public void ApplyConfiguredBackdrop(bool force = true) => BackdropManager.ApplyConfiguredBackdrop(force);

    public static bool IsWallpaperBackdrop(string? backdropType) => BackdropManager.IsWallpaperBackdrop(backdropType);

    public static BitmapImage? LoadOptimizedBitmap(string path, int decodeWidth = 1920) => BackdropManager.LoadOptimizedBitmap(path, decodeWidth);

    public static string? GetActiveDesktopWallpaperPath() => BackdropManager.GetActiveDesktopWallpaperPath();

    public void CancelPendingWallpaperLoad() => BackdropManager.CancelPendingWallpaperLoad();

    private void OnWallpaperVideoMediaOpened(object? sender, RoutedEventArgs e)
    {
        if (WallpaperVideo == null) return;
        BackdropManager.NotifyWpfVideoOpened();
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(250));
        WallpaperVideo.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void OnWallpaperVideoMediaEnded(object? sender, RoutedEventArgs e)
    {
        if (WallpaperVideo == null) return;
        try
        {
            WallpaperVideo.Position = TimeSpan.Zero;
            WallpaperVideo.Play();
            BackdropManager.NotifyWpfVideoLooped();
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "MainWindow.WallpaperVideoLoop");
        }
    }

    private void OnWallpaperVideoBufferingStarted(object? sender, RoutedEventArgs e) =>
        BackdropManager.NotifyWpfVideoBuffering(true);

    private void OnWallpaperVideoBufferingEnded(object? sender, RoutedEventArgs e) =>
        BackdropManager.NotifyWpfVideoBuffering(false);

    private void OnWallpaperVideoMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        string failedPath = BackdropManager.CurrentLoadedWallpaperPath ?? string.Empty;
        BackdropManager.HandleVideoPlaybackFailed(failedPath, e.ErrorException?.Message ?? "MediaElement failed");
    }

    public void ShowToast(string message, bool isError = false) =>
        RootToastBanner?.Show(message, isError);

    public void ShowToast(string message, bool isError, string? title) =>
        RootToastBanner?.Show(message, isError, title);

    private void OnContentScrollViewerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateWallpaperParallax();
        if (Math.Abs(e.VerticalChange) > 0.05 || Math.Abs(e.HorizontalChange) > 0.05)
        {
            Presentation.Controls.TileControl.SuppressRevealForScrolling();
        }
    }

    public void UpdateWallpaperParallax() => BackdropManager.UpdateWallpaperParallax();

    public void TeardownWallpaperVideo() => BackdropManager.TeardownWallpaperVideo();

    private void UpdateBackdropMenuChecks()
    {
        if (BackdropMicaItem != null)
            BackdropMicaItem.IsChecked = string.Equals(Settings.BackdropType, "Mica", StringComparison.OrdinalIgnoreCase);
        if (BackdropAcrylicItem != null)
            BackdropAcrylicItem.IsChecked = string.Equals(Settings.BackdropType, "Acrylic", StringComparison.OrdinalIgnoreCase);

        bool isStatic = BackdropManager.IsStaticWallpaper(Settings.BackdropType);
        bool isLive = BackdropManager.IsLiveShader(Settings.BackdropType);
        bool isVideo = string.Equals(Settings.BackdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase) &&
                       DailyWallpaperService.IsVideoWallpaper(Settings.CustomWallpaperPath);

        if (BackdropDesktopWallpaperItem != null)
            BackdropDesktopWallpaperItem.IsChecked = string.Equals(Settings.BackdropType, "DesktopWallpaper", StringComparison.OrdinalIgnoreCase);
        if (BackdropBingDailyItem != null)
            BackdropBingDailyItem.IsChecked = string.Equals(Settings.BackdropType, "BingDaily", StringComparison.OrdinalIgnoreCase);
        if (BackdropSpotlightDailyItem != null)
            BackdropSpotlightDailyItem.IsChecked = string.Equals(Settings.BackdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase);
        if (BackdropCustomImageItem != null)
            BackdropCustomImageItem.IsChecked = isStatic && !isVideo && string.Equals(Settings.BackdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase);
        bool isSlideshow = string.Equals(Settings.BackdropType, "Slideshow", StringComparison.OrdinalIgnoreCase);
        if (BackdropSlideshowItem != null)
            BackdropSlideshowItem.IsChecked = isSlideshow;
        if (BackdropNextSlideItem != null)
            BackdropNextSlideItem.Visibility = isSlideshow && !string.IsNullOrWhiteSpace(Settings.SlideshowFolderPath)
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (BackdropOnlineVideoItem != null)
            BackdropOnlineVideoItem.IsChecked = BackdropManager.IsOnlineVideoBackdrop(Settings.BackdropType);

        // Live Wallpapers
        string currentLiveShader = Settings.WallpaperEffect ?? "Starfield";
        if (LiveStarfieldItem != null) LiveStarfieldItem.IsChecked = isLive && string.Equals(currentLiveShader, "Starfield", StringComparison.OrdinalIgnoreCase);
        if (LiveDeepSpaceItem != null) LiveDeepSpaceItem.IsChecked = isLive && string.Equals(currentLiveShader, "DeepSpace", StringComparison.OrdinalIgnoreCase);
        if (LiveCyberTunnelItem != null) LiveCyberTunnelItem.IsChecked = isLive && string.Equals(currentLiveShader, "CyberTunnel", StringComparison.OrdinalIgnoreCase);
        if (LiveFluidWavesItem != null) LiveFluidWavesItem.IsChecked = isLive && string.Equals(currentLiveShader, "FluidWaves", StringComparison.OrdinalIgnoreCase);
        if (LiveNeonClockItem != null) LiveNeonClockItem.IsChecked = isLive && string.Equals(currentLiveShader, "NeonClock", StringComparison.OrdinalIgnoreCase);
        if (LiveCircuitItem != null) LiveCircuitItem.IsChecked = isLive && string.Equals(currentLiveShader, "Circuit", StringComparison.OrdinalIgnoreCase);
        if (LiveEtherItem != null) LiveEtherItem.IsChecked = isLive && string.Equals(currentLiveShader, "Ether", StringComparison.OrdinalIgnoreCase);
        if (LiveSmokeFogItem != null) LiveSmokeFogItem.IsChecked = isLive && string.Equals(currentLiveShader, "SmokeFog", StringComparison.OrdinalIgnoreCase);
        if (LiveKalisetItem != null) LiveKalisetItem.IsChecked = isLive && string.Equals(currentLiveShader, "Kaliset", StringComparison.OrdinalIgnoreCase);
        if (LiveKoiPondItem != null) LiveKoiPondItem.IsChecked = isLive && string.Equals(currentLiveShader, "KoiPond", StringComparison.OrdinalIgnoreCase);
        if (LiveInkItem != null) LiveInkItem.IsChecked = isLive && string.Equals(currentLiveShader, "Ink", StringComparison.OrdinalIgnoreCase);
        if (LiveWaterCausticsItem != null) LiveWaterCausticsItem.IsChecked = isLive && string.Equals(currentLiveShader, "WaterCaustics", StringComparison.OrdinalIgnoreCase);
        if (LivePlasmaItem != null) LivePlasmaItem.IsChecked = isLive && string.Equals(currentLiveShader, "Plasma", StringComparison.OrdinalIgnoreCase);
        if (LiveAutumnLeavesItem != null) LiveAutumnLeavesItem.IsChecked = isLive && string.Equals(currentLiveShader, "AutumnLeaves", StringComparison.OrdinalIgnoreCase);

        if (LivePebblesRoseItem != null) LivePebblesRoseItem.IsChecked = isLive && (string.Equals(currentLiveShader, "Pebbles_Rose", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Pebbles", StringComparison.OrdinalIgnoreCase));
        if (LivePebblesAmberItem != null) LivePebblesAmberItem.IsChecked = isLive && string.Equals(currentLiveShader, "Pebbles_Amber", StringComparison.OrdinalIgnoreCase);
        if (LivePebblesIceItem != null) LivePebblesIceItem.IsChecked = isLive && string.Equals(currentLiveShader, "Pebbles_Ice", StringComparison.OrdinalIgnoreCase);
        if (LivePebblesObsidianItem != null) LivePebblesObsidianItem.IsChecked = isLive && string.Equals(currentLiveShader, "Pebbles_Obsidian", StringComparison.OrdinalIgnoreCase);
        if (LivePebblesRerankItem != null) LivePebblesRerankItem.IsChecked = isLive && string.Equals(currentLiveShader, "Pebbles_Rerank", StringComparison.OrdinalIgnoreCase);
        if (LivePebblesTranslateItem != null) LivePebblesTranslateItem.IsChecked = isLive && string.Equals(currentLiveShader, "Pebbles_Translate", StringComparison.OrdinalIgnoreCase);

        if (LiveSpectrumNorthSmallItem != null) LiveSpectrumNorthSmallItem.IsChecked = isLive && (string.Equals(currentLiveShader, "Spectrum_NorthSmall", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Spectrum", StringComparison.OrdinalIgnoreCase));
        if (LiveSpectrumPrismItem != null) LiveSpectrumPrismItem.IsChecked = isLive && string.Equals(currentLiveShader, "Spectrum_Prism", StringComparison.OrdinalIgnoreCase);
        if (LiveSpectrumSunsetItem != null) LiveSpectrumSunsetItem.IsChecked = isLive && string.Equals(currentLiveShader, "Spectrum_Sunset", StringComparison.OrdinalIgnoreCase);

        if (LiveMeadowDynamicItem != null) LiveMeadowDynamicItem.IsChecked = isLive && (string.Equals(currentLiveShader, "Meadow_Dynamic", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Meadow", StringComparison.OrdinalIgnoreCase));
        if (LiveMeadowSummerItem != null) LiveMeadowSummerItem.IsChecked = isLive && string.Equals(currentLiveShader, "Meadow_Summer", StringComparison.OrdinalIgnoreCase);
        if (LiveMeadowCottageItem != null) LiveMeadowCottageItem.IsChecked = isLive && string.Equals(currentLiveShader, "Meadow_Cottage", StringComparison.OrdinalIgnoreCase);
        if (LiveMeadowPaleBlueItem != null) LiveMeadowPaleBlueItem.IsChecked = isLive && string.Equals(currentLiveShader, "Meadow_PaleBlue", StringComparison.OrdinalIgnoreCase);
        if (LiveMeadowLonelyItem != null) LiveMeadowLonelyItem.IsChecked = isLive && string.Equals(currentLiveShader, "Meadow_Lonely", StringComparison.OrdinalIgnoreCase);
        if (LiveMeadowNightItem != null) LiveMeadowNightItem.IsChecked = isLive && string.Equals(currentLiveShader, "Meadow_Night", StringComparison.OrdinalIgnoreCase);
        if (LiveMeadowMonoItem != null) LiveMeadowMonoItem.IsChecked = isLive && (string.Equals(currentLiveShader, "Meadow_Mono", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Meadow_BlackAndWhite", StringComparison.OrdinalIgnoreCase));

        if (LiveEarthRealtimeItem != null) LiveEarthRealtimeItem.IsChecked = isLive && string.Equals(currentLiveShader, "Earth_Realtime", StringComparison.OrdinalIgnoreCase);
        if (LiveEarthCinematicItem != null) LiveEarthCinematicItem.IsChecked = isLive && (string.Equals(currentLiveShader, "Earth_Cinematic", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Earth", StringComparison.OrdinalIgnoreCase) || string.Equals(currentLiveShader, "Planet_Procedural", StringComparison.OrdinalIgnoreCase));
        if (LiveMarsItem != null) LiveMarsItem.IsChecked = isLive && string.Equals(currentLiveShader, "Mars", StringComparison.OrdinalIgnoreCase);
        if (LiveJupiterItem != null) LiveJupiterItem.IsChecked = isLive && string.Equals(currentLiveShader, "Jupiter", StringComparison.OrdinalIgnoreCase);
        if (LiveVenusItem != null) LiveVenusItem.IsChecked = isLive && string.Equals(currentLiveShader, "Venus", StringComparison.OrdinalIgnoreCase);
        if (LiveMercuryItem != null) LiveMercuryItem.IsChecked = isLive && string.Equals(currentLiveShader, "Mercury", StringComparison.OrdinalIgnoreCase);
        if (LiveMoonItem != null) LiveMoonItem.IsChecked = isLive && string.Equals(currentLiveShader, "Moon", StringComparison.OrdinalIgnoreCase);

        if (LiveCustomVideoItem != null) LiveCustomVideoItem.IsChecked = isVideo;

        // Dimming and Parallax
        bool canDim = BackdropManager.SupportsDimming(Settings.BackdropType);
        bool canParallax = BackdropManager.SupportsParallax(Settings.BackdropType);
        string dimPreset = BackdropCatalog.NormalizeDimPreset(Settings.WallpaperDimPreset);

        if (WallpaperDimmingMenuItem != null) WallpaperDimmingMenuItem.IsEnabled = canDim;
        if (DimLightItem != null)
        {
            DimLightItem.IsChecked = dimPreset == "Light";
            DimLightItem.IsEnabled = canDim;
        }
        if (DimBalancedItem != null)
        {
            DimBalancedItem.IsChecked = dimPreset == "Balanced";
            DimBalancedItem.IsEnabled = canDim;
        }
        if (DimHeavyItem != null)
        {
            DimHeavyItem.IsChecked = dimPreset == "Heavy";
            DimHeavyItem.IsEnabled = canDim;
        }

        if (WallpaperParallaxMenuItem != null) WallpaperParallaxMenuItem.IsEnabled = canParallax;
        if (ParallaxEnabledItem != null)
        {
            ParallaxEnabledItem.IsChecked = Settings.WallpaperParallax;
            ParallaxEnabledItem.IsEnabled = canParallax;
        }
        if (ParallaxDisabledItem != null)
        {
            ParallaxDisabledItem.IsChecked = !Settings.WallpaperParallax;
            ParallaxDisabledItem.IsEnabled = canParallax;
        }

        bool canOverlayEffect = BackdropManager.SupportsOverlayEffects(Settings.BackdropType);
        string overlayEffect = Settings.WallpaperOverlayEffect ?? "None";
        bool hasOverlayEffect = MetroShaderEffect.IsOverlayEffectSupported(overlayEffect);

        if (WallpaperEffectsMenuItem != null) WallpaperEffectsMenuItem.IsEnabled = canOverlayEffect;
        if (WallpaperEffectNoneItem != null)
        {
            WallpaperEffectNoneItem.IsChecked = !hasOverlayEffect;
            WallpaperEffectNoneItem.IsEnabled = canOverlayEffect;
        }
        if (WallpaperEffectRainyGlassItem != null)
        {
            WallpaperEffectRainyGlassItem.IsChecked = string.Equals(overlayEffect, "RainyGlass", StringComparison.OrdinalIgnoreCase);
            WallpaperEffectRainyGlassItem.IsEnabled = canOverlayEffect;
        }
    }
}
