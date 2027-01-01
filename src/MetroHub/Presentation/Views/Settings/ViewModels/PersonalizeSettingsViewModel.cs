using System;
using System.Collections.Generic;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

using MetroHub.Core.Media;

namespace MetroHub.Presentation.Views.Settings.ViewModels;

/// <summary>
/// Represents a selectable tile corner preset in Personalize settings.
/// </summary>
public sealed record TileCornerOption(string Label, int Radius);

/// <summary>
/// Represents a selectable default pin tile size in Personalize settings.
/// </summary>
public sealed record TileSizeOption(string Id, string Label);

/// <summary>
/// Represents a selectable tile edge highlight style in Personalize settings.
/// </summary>
public sealed record EdgeHighlightOption(string Id, string Label);

/// <summary>
/// ViewModel for Pillar 2: Personalize (Background & Material, Tiles).
/// </summary>
public sealed partial class PersonalizeSettingsViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;
    private bool _isInitializing;

    public IReadOnlyList<TileCornerOption> TileCornerOptions { get; } =
    [
        new("Square", 0),
        new("Subtle", 2),
        new("Medium", 4),
        new("Rounded", 8)
    ];

    public IReadOnlyList<TileSizeOption> TileSizeOptions { get; } =
    [
        new("Small", "Small (1x1)"),
        new("Medium", "Medium (2x2)"),
        new("Wide", "Wide (4x2)")
    ];

    public IReadOnlyList<EdgeHighlightOption> EdgeHighlightOptions { get; } =
    [
        new("White", "White"),
        new("SystemAccent", "System Accent")
    ];

    public IReadOnlyList<BackdropModeOption> BackdropModes => BackdropCatalog.Modes;
    public IReadOnlyList<BackdropShaderPreset> ShaderPresets => BackdropCatalog.ShaderPresets;
    public IReadOnlyList<WallpaperDimPresetOption> DimPresets => BackdropCatalog.DimPresets;
    public IReadOnlyList<WallpaperOverlayOption> OverlayEffects => BackdropCatalog.OverlayEffects;
    public IReadOnlyList<SlideshowIntervalOption> SlideshowIntervals => BackdropCatalog.SlideshowIntervals;
    public IReadOnlyList<OnlineVideoQualityOption> OnlineVideoQualities => BackdropCatalog.OnlineVideoQualities;

    [ObservableProperty]
    private TileCornerOption _selectedTileCorner;

    [ObservableProperty]
    private TileSizeOption _selectedDefaultTileSize;

    [ObservableProperty]
    private EdgeHighlightOption _selectedEdgeHighlight;

    [ObservableProperty]
    private bool _enableTileHoverGlow = true;

    [ObservableProperty]
    private bool _enableWidgetHoverGlow;

    [ObservableProperty]
    private bool _defaultColourfulTiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomWallpaperMode))]
    [NotifyPropertyChangedFor(nameof(IsSlideshowMode))]
    [NotifyPropertyChangedFor(nameof(IsOnlineVideoMode))]
    [NotifyPropertyChangedFor(nameof(IsLiveShaderMode))]
    private BackdropModeOption _selectedBackdropMode;

    [ObservableProperty]
    private BackdropShaderPreset _selectedShaderPreset;

    [ObservableProperty]
    private WallpaperDimPresetOption _selectedDimPreset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DimLightText))]
    private int _dimLightPercent = 50;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DimMediumText))]
    private int _dimMediumPercent = 70;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DimHeavyText))]
    private int _dimHeavyPercent = 85;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AcrylicOpacityText))]
    private int _acrylicOpacityPercent = 60;

    [ObservableProperty]
    private bool _wallpaperParallax = true;

    [ObservableProperty]
    private WallpaperOverlayOption _selectedOverlayEffect;

    [ObservableProperty]
    private string _customWallpaperDisplayName = "No file selected";

    [ObservableProperty]
    private SlideshowIntervalOption _selectedSlideshowInterval;

    [ObservableProperty]
    private bool _slideshowIncludeSubfolders;

    [ObservableProperty]
    private bool _slideshowShuffle = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideshowFolderDisplayName), nameof(HasSlideshowFolder))]
    private string? _slideshowFolderPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebmUnblockOption))]
    private OnlineVideoQualityOption _selectedOnlineVideoQuality;

    [ObservableProperty]
    private string _activeOnlineVideoTitle = "No video selected";

    [ObservableProperty]
    private bool _showMediaControlOverlay = true;

    public bool IsCustomWallpaperMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase);

    public bool IsSlideshowMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "Slideshow", StringComparison.OrdinalIgnoreCase);

    public bool IsOnlineVideoMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);

    public bool IsLiveShaderMode =>
        BackdropManager.IsLiveShader(SelectedBackdropMode.BackdropType);

    public bool ShowWebmUnblockOption =>
        SelectedOnlineVideoQuality.MaxHeight > 1080 && HardwareVideoCapabilities.NeedsWebmUnblockFor2K4K();

    public string SlideshowFolderDisplayName => FormatFolderName(SlideshowFolderPath);
    public bool HasSlideshowFolder => !string.IsNullOrWhiteSpace(SlideshowFolderPath);

    public string DimLightText => $"{DimLightPercent}%";
    public string DimMediumText => $"{DimMediumPercent}%";
    public string DimHeavyText => $"{DimHeavyPercent}%";
    public string AcrylicOpacityText => $"{AcrylicOpacityPercent}%";

    public PersonalizeSettingsViewModel(SettingsService? settingsService = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        var current = _settingsService.Current;

        _isInitializing = true;
        try
        {
            _selectedTileCorner = FindOption(TileCornerOptions, o => o.Radius == current.TileCornerRadius, TileCornerOptions[1]);
            _selectedDefaultTileSize = FindOption(
                TileSizeOptions,
                s => string.Equals(s.Id, current.DefaultTileSize, StringComparison.OrdinalIgnoreCase),
                TileSizeOptions[1]);
            _selectedEdgeHighlight = FindOption(
                EdgeHighlightOptions,
                e => string.Equals(e.Id, current.EdgeHighlightStyle, StringComparison.OrdinalIgnoreCase),
                EdgeHighlightOptions[0]);
            _enableTileHoverGlow = current.EnableTileHoverGlow;
            _enableWidgetHoverGlow = current.EnableWidgetHoverGlow;
            _defaultColourfulTiles = current.DefaultColourfulTiles;

            _selectedBackdropMode = FindOption(
                BackdropModes,
                m => string.Equals(m.BackdropType, current.BackdropType, StringComparison.OrdinalIgnoreCase),
                BackdropModes[0]);

            string normalizedShader = BackdropCatalog.NormalizeShaderId(current.WallpaperEffect);
            _selectedShaderPreset = FindOption(
                ShaderPresets,
                s => string.Equals(s.Id, normalizedShader, StringComparison.OrdinalIgnoreCase),
                ShaderPresets[0]);

            string normalizedPreset = BackdropCatalog.NormalizeDimPreset(current.WallpaperDimPreset);
            _selectedDimPreset = FindOption(
                DimPresets,
                p => string.Equals(p.Id, normalizedPreset, StringComparison.OrdinalIgnoreCase),
                DimPresets[1]);

            _dimLightPercent = ToPercent(current.WallpaperDimLight, 0, 95);
            _dimMediumPercent = ToPercent(current.WallpaperDimBalanced, 0, 95);
            _dimHeavyPercent = ToPercent(current.WallpaperDimHeavy, 0, 95);
            _acrylicOpacityPercent = ToPercent(current.AcrylicOpacity, 10, 95);

            _wallpaperParallax = current.WallpaperParallax;

            _selectedOverlayEffect = FindOption(
                OverlayEffects,
                e => string.Equals(e.Id, current.WallpaperOverlayEffect, StringComparison.OrdinalIgnoreCase),
                OverlayEffects[0]);

            _customWallpaperDisplayName = FormatWallpaperName(current.CustomWallpaperPath);

            int normalizedInterval = BackdropCatalog.NormalizeSlideshowIntervalMinutes(current.SlideshowIntervalMinutes);
            _selectedSlideshowInterval = FindOption(
                SlideshowIntervals,
                i => i.Minutes == normalizedInterval,
                SlideshowIntervals[2]);
            _slideshowIncludeSubfolders = current.SlideshowIncludeSubfolders;
            _slideshowShuffle = current.SlideshowShuffle;
            _slideshowFolderPath = current.SlideshowFolderPath;

            int normalizedQuality = BackdropCatalog.NormalizeOnlineVideoHeight(current.OnlineVideoMaxHeight);
            _selectedOnlineVideoQuality = FindOption(
                OnlineVideoQualities,
                q => q.MaxHeight == normalizedQuality,
                OnlineVideoQualities[0]);

            _activeOnlineVideoTitle = FormatActiveOnlineVideoTitle(current);
            _showMediaControlOverlay = current.ShowMediaControlOverlay;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    public void SetCustomWallpaperPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;

        _settingsService.Current.CustomWallpaperPath = filePath;
        _settingsService.Current.BackdropType = "Wallpaper";
        CustomWallpaperDisplayName = FormatWallpaperName(filePath);
        SelectBackdropModeSilently("Wallpaper");
        _settingsService.NotifyChanged(nameof(AppSettings.BackdropType));
    }

    public void SetSlideshowFolderPath(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;

        bool backdropChanged = !string.Equals(_settingsService.Current.BackdropType, "Slideshow", StringComparison.OrdinalIgnoreCase);
        _settingsService.Current.SlideshowFolderPath = folderPath;
        _settingsService.Current.SlideshowCurrentPath = null;
        _settingsService.Current.SlideshowLastChangedUtc = null;
        _settingsService.Current.BackdropType = "Slideshow";

        SlideshowFolderPath = folderPath;
        SelectBackdropModeSilently("Slideshow");
        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.SlideshowFolderPath));
    }

    private void SelectBackdropModeSilently(string backdropType)
    {
        _isInitializing = true;
        try
        {
            SelectedBackdropMode = FindOption(
                BackdropModes,
                m => string.Equals(m.BackdropType, backdropType, StringComparison.OrdinalIgnoreCase),
                BackdropModes[0]);
        }
        finally
        {
            _isInitializing = false;
        }
    }

    public void NextSlideshowWallpaper()
    {
        if (!HasSlideshowFolder) return;

        _settingsService.Current.SlideshowLastChangedUtc = null;
        _settingsService.NotifyChanged(nameof(AppSettings.SlideshowCurrentPath));
    }

    public event Action? OnlineVideoPickerRequested;

    public void RefreshOnlineVideoSummary()
    {
        ActiveOnlineVideoTitle = FormatActiveOnlineVideoTitle(_settingsService.Current);
    }

    public void SyncBackdropModeFromSettings()
    {
        SelectBackdropModeSilently(_settingsService.Current.BackdropType);
    }

    private static string FormatActiveOnlineVideoTitle(AppSettings settings)
    {
        string? activeUrl = settings.OnlineVideoUrl?.Trim();
        if (string.IsNullOrEmpty(activeUrl))
        {
            return "No video selected";
        }

        if (settings.OnlineVideoHistory is not null)
        {
            foreach (OnlineVideoHistoryItem item in settings.OnlineVideoHistory)
            {
                if (string.Equals(item.Url?.Trim(), activeUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return string.IsNullOrWhiteSpace(item.Title) ? activeUrl : item.Title.Trim();
                }
            }
        }

        return activeUrl;
    }

    private static int ToPercent(double opacity, int minPercent, int maxPercent) =>
        Math.Clamp((int)Math.Round(opacity * 100.0), minPercent, maxPercent);

    private static string FormatWallpaperName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "No file selected";
        string name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static string FormatFolderName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "No folder selected";
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static T FindOption<T>(IReadOnlyList<T> items, Func<T, bool> predicate, T fallback)
    {
        foreach (var item in items)
        {
            if (predicate(item)) return item;
        }

        return fallback;
    }

    private void UpdateDimPresetOpacity(string presetId, int percent, Action<double> assign)
    {
        if (_isInitializing) return;

        double opacity = Math.Clamp(Math.Round(percent / 100.0, 2), 0.0, 0.95);
        assign(opacity);
        _settingsService.NotifyChanged(presetId switch
        {
            "Light" => nameof(AppSettings.WallpaperDimLight),
            "Heavy" => nameof(AppSettings.WallpaperDimHeavy),
            _ => nameof(AppSettings.WallpaperDimBalanced)
        });

        if (string.Equals(SelectedDimPreset.Id, presetId, StringComparison.OrdinalIgnoreCase))
        {
            _settingsService.Current.WallpaperDimOpacity = opacity;
            _settingsService.NotifyChanged(nameof(AppSettings.WallpaperDimOpacity));
        }
    }

    partial void OnSelectedTileCornerChanged(TileCornerOption value)
    {
        if (_isInitializing || value is null) return;
        if (_settingsService.Current.TileCornerRadius == value.Radius) return;

        _settingsService.Current.TileCornerRadius = value.Radius;
        _settingsService.NotifyChanged(nameof(AppSettings.TileCornerRadius));
    }

    partial void OnSelectedEdgeHighlightChanged(EdgeHighlightOption value)
    {
        if (_isInitializing || value is null) return;
        if (string.Equals(_settingsService.Current.EdgeHighlightStyle, value.Id, StringComparison.OrdinalIgnoreCase)) return;

        _settingsService.Current.EdgeHighlightStyle = value.Id;
        _settingsService.NotifyChanged(nameof(AppSettings.EdgeHighlightStyle));
    }

    partial void OnEnableTileHoverGlowChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.EnableTileHoverGlow = value;
        _settingsService.NotifyChanged(nameof(AppSettings.EnableTileHoverGlow));
    }

    partial void OnEnableWidgetHoverGlowChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.EnableWidgetHoverGlow = value;
        _settingsService.NotifyChanged(nameof(AppSettings.EnableWidgetHoverGlow));
    }

    partial void OnDefaultColourfulTilesChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.DefaultColourfulTiles = value;
        _settingsService.NotifyChanged(nameof(AppSettings.DefaultColourfulTiles));
    }

    partial void OnSelectedBackdropModeChanged(BackdropModeOption value)
    {
        if (_isInitializing || value is null) return;
        if (string.Equals(_settingsService.Current.BackdropType, value.BackdropType, StringComparison.OrdinalIgnoreCase)) return;

        if (string.Equals(value.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(_settingsService.Current.OnlineVideoUrl))
        {
            OnlineVideoPickerRequested?.Invoke();
            return;
        }

        if (string.Equals(value.BackdropType, "LiveShader", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_settingsService.Current.WallpaperEffect, "None", StringComparison.OrdinalIgnoreCase))
        {
            _settingsService.Current.WallpaperEffect = SelectedShaderPreset.Id;
        }

        _settingsService.Current.BackdropType = value.BackdropType;
        _settingsService.NotifyChanged(nameof(AppSettings.BackdropType));
    }

    partial void OnSelectedShaderPresetChanged(BackdropShaderPreset value)
    {
        if (_isInitializing || value is null) return;
        if (string.Equals(_settingsService.Current.WallpaperEffect, value.Id, StringComparison.OrdinalIgnoreCase)) return;

        _settingsService.Current.WallpaperEffect = value.Id;
        _settingsService.NotifyChanged(nameof(AppSettings.WallpaperEffect));
    }

    partial void OnSelectedDimPresetChanged(WallpaperDimPresetOption value)
    {
        if (_isInitializing || value is null) return;

        _settingsService.Current.WallpaperDimPreset = value.Id;
        _settingsService.Current.WallpaperDimOpacity = BackdropCatalog.GetDimOpacity(_settingsService.Current, value.Id);
        _settingsService.NotifyChanged(nameof(AppSettings.WallpaperDimPreset));
        _settingsService.NotifyChanged(nameof(AppSettings.WallpaperDimOpacity));
    }

    partial void OnDimLightPercentChanged(int value) =>
        UpdateDimPresetOpacity("Light", value, v => _settingsService.Current.WallpaperDimLight = v);

    partial void OnDimMediumPercentChanged(int value) =>
        UpdateDimPresetOpacity("Balanced", value, v => _settingsService.Current.WallpaperDimBalanced = v);

    partial void OnDimHeavyPercentChanged(int value) =>
        UpdateDimPresetOpacity("Heavy", value, v => _settingsService.Current.WallpaperDimHeavy = v);

    partial void OnAcrylicOpacityPercentChanged(int value)
    {
        if (_isInitializing) return;

        double opacity = Math.Clamp(Math.Round(value / 100.0, 2), 0.10, 0.95);
        if (Math.Abs(_settingsService.Current.AcrylicOpacity - opacity) < 0.005) return;

        _settingsService.Current.AcrylicOpacity = opacity;
        _settingsService.NotifyChanged(nameof(AppSettings.AcrylicOpacity));
    }

    partial void OnWallpaperParallaxChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.WallpaperParallax = value;
        _settingsService.NotifyChanged(nameof(AppSettings.WallpaperParallax));
    }

    partial void OnSelectedOverlayEffectChanged(WallpaperOverlayOption value)
    {
        if (_isInitializing || value is null) return;
        if (string.Equals(_settingsService.Current.WallpaperOverlayEffect, value.Id, StringComparison.OrdinalIgnoreCase)) return;

        _settingsService.Current.WallpaperOverlayEffect = value.Id;
        _settingsService.NotifyChanged(nameof(AppSettings.WallpaperOverlayEffect));
    }

    partial void OnSelectedSlideshowIntervalChanged(SlideshowIntervalOption value)
    {
        if (_isInitializing || value is null) return;
        if (_settingsService.Current.SlideshowIntervalMinutes == value.Minutes) return;

        _settingsService.Current.SlideshowIntervalMinutes = value.Minutes;
        _settingsService.NotifyChanged(nameof(AppSettings.SlideshowIntervalMinutes));
    }

    partial void OnSlideshowIncludeSubfoldersChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.SlideshowIncludeSubfolders = value;
        _settingsService.NotifyChanged(nameof(AppSettings.SlideshowIncludeSubfolders));
    }

    partial void OnSlideshowShuffleChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.SlideshowShuffle = value;
        _settingsService.NotifyChanged(nameof(AppSettings.SlideshowShuffle));
    }

    partial void OnSelectedOnlineVideoQualityChanged(OnlineVideoQualityOption value)
    {
        if (_isInitializing || value is null) return;
        if (_settingsService.Current.OnlineVideoMaxHeight == value.MaxHeight) return;

        _settingsService.Current.OnlineVideoMaxHeight = value.MaxHeight;
        _settingsService.NotifyChanged(nameof(AppSettings.OnlineVideoMaxHeight));
    }

    partial void OnShowMediaControlOverlayChanged(bool value)
    {
        if (_isInitializing) return;
        _settingsService.Current.ShowMediaControlOverlay = value;
        _settingsService.NotifyChanged(nameof(AppSettings.ShowMediaControlOverlay));
    }

    public void EnableWebmPlayback()
    {
        if (!HardwareVideoCapabilities.TryUnblockWebmByteStreamHandler())
        {
            return;
        }

        OnPropertyChanged(nameof(ShowWebmUnblockOption));
        OnlineVideoResolver.Instance.Invalidate();
        _settingsService.NotifyChanged(nameof(AppSettings.OnlineVideoMaxHeight));
    }

    partial void OnSelectedDefaultTileSizeChanged(TileSizeOption value)
    {
        if (_isInitializing || value is null) return;
        if (string.Equals(_settingsService.Current.DefaultTileSize, value.Id, StringComparison.OrdinalIgnoreCase)) return;

        _settingsService.Current.DefaultTileSize = value.Id;
        _settingsService.NotifyChanged(nameof(AppSettings.DefaultTileSize));
    }
}
