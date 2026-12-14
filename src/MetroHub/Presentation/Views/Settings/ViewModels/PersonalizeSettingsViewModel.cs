using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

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
/// Represents a saved online video link entry in Personalize settings.
/// </summary>
public sealed partial class OnlineVideoHistoryRow : ObservableObject
{
    public OnlineVideoHistoryRow(string url, string title, bool isActive = false)
    {
        Url = url;
        Title = title;
        _isActive = isActive;
    }

    public string Url { get; }
    public string Title { get; }

    [ObservableProperty]
    private bool _isActive;
}

/// <summary>
/// ViewModel for Pillar 2: Personalize (Background & Material, Tiles).
/// </summary>
public sealed partial class PersonalizeSettingsViewModel : ObservableObject, IDisposable
{
    private const string OnlineVideoResolveErrorText = "Couldn't play that link. Check the URL and try again.";

    private readonly SettingsService _settingsService;
    private readonly Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>> _onlineVideoResolver;
    private CancellationTokenSource? _onlineVideoCts;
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
    private string _onlineVideoInputUrl = string.Empty;

    [ObservableProperty]
    private OnlineVideoQualityOption _selectedOnlineVideoQuality;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotResolvingOnlineVideo))]
    private bool _isResolvingOnlineVideo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOnlineVideoStatus))]
    private string _onlineVideoStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasOnlineVideoError;

    public ObservableCollection<OnlineVideoHistoryRow> OnlineVideoHistory { get; } = [];

    public bool IsCustomWallpaperMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase);

    public bool IsSlideshowMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "Slideshow", StringComparison.OrdinalIgnoreCase);

    public bool IsOnlineVideoMode =>
        string.Equals(SelectedBackdropMode.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);

    public bool IsLiveShaderMode =>
        BackdropManager.IsLiveShader(SelectedBackdropMode.BackdropType);

    public bool IsNotResolvingOnlineVideo => !IsResolvingOnlineVideo;
    public bool HasOnlineVideoStatus => !string.IsNullOrWhiteSpace(OnlineVideoStatusText);
    public bool HasOnlineVideoHistory => OnlineVideoHistory.Count > 0;

    public string SlideshowFolderDisplayName => FormatFolderName(SlideshowFolderPath);
    public bool HasSlideshowFolder => !string.IsNullOrWhiteSpace(SlideshowFolderPath);

    public string DimLightText => $"{DimLightPercent}%";
    public string DimMediumText => $"{DimMediumPercent}%";
    public string DimHeavyText => $"{DimHeavyPercent}%";
    public string AcrylicOpacityText => $"{AcrylicOpacityPercent}%";

    public PersonalizeSettingsViewModel(SettingsService? settingsService = null)
        : this(settingsService, onlineVideoResolver: null)
    {
    }

    internal PersonalizeSettingsViewModel(
        SettingsService? settingsService,
        Func<string, int, Action<string>?, CancellationToken, Task<OnlineVideoResolution>>? onlineVideoResolver)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        _onlineVideoResolver = onlineVideoResolver ?? OnlineVideoResolver.Instance.ResolveAsync;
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

            SyncOnlineVideoHistory();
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

    public async Task SearchOnlineVideoAsync()
    {
        CancelPendingOnlineVideoResolve();

        string trimmedUrl = OnlineVideoInputUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedUrl))
        {
            IsResolvingOnlineVideo = false;
            HasOnlineVideoError = false;
            OnlineVideoStatusText = string.Empty;
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        _onlineVideoCts = cts;

        int sid = VideoWallpaperLog.NextId();
        HasOnlineVideoError = false;
        OnlineVideoStatusText = "Loading...";
        IsResolvingOnlineVideo = true;

        try
        {
            int maxHeight = SelectedOnlineVideoQuality?.MaxHeight
                ?? BackdropCatalog.NormalizeOnlineVideoHeight(_settingsService.Current.OnlineVideoMaxHeight);
            VideoWallpaperLog.Section($"UI Search #{sid} (OnlineVideo)");
            VideoWallpaperLog.Info("UI", "Search", $"url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}  maxHeight={maxHeight}");

            void OnStatus(string status)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_onlineVideoCts, cts))
                {
                    return;
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.CheckAccess())
                {
                    dispatcher.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && ReferenceEquals(_onlineVideoCts, cts))
                        {
                            OnlineVideoStatusText = status;
                        }
                    }).FireAndForget("PersonalizeSettingsViewModel.StatusCallback");
                }
                else
                {
                    OnlineVideoStatusText = status;
                }
            }

            OnlineVideoResolution resolved = await _onlineVideoResolver(trimmedUrl, maxHeight, OnStatus, ct)
                .ConfigureAwait(true);

            if (ct.IsCancellationRequested || !ReferenceEquals(_onlineVideoCts, cts))
            {
                return;
            }

            var current = _settingsService.Current;
            current.OnlineVideoHistory ??= [];

            string effectiveTitle = string.IsNullOrWhiteSpace(resolved.Title) ? trimmedUrl : resolved.Title.Trim();
            current.OnlineVideoHistory.RemoveAll(item =>
                string.Equals(item.Url, trimmedUrl, StringComparison.OrdinalIgnoreCase));
            current.OnlineVideoHistory.Insert(0, new OnlineVideoHistoryItem(trimmedUrl, effectiveTitle));

            bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
            current.OnlineVideoUrl = trimmedUrl;
            current.BackdropType = "OnlineVideo";
            SelectBackdropModeSilently("OnlineVideo");
            SyncOnlineVideoHistory();

            OnlineVideoInputUrl = string.Empty;
            HasOnlineVideoError = false;
            OnlineVideoStatusText = OnlineVideoResolver.FormatResolutionNotice(
                maxHeight,
                resolved,
                HardwareVideoCapabilities.Current);

            VideoWallpaperLog.Info("UI", "Applied", $"title=\"{effectiveTitle}\"  backdropChanged={backdropChanged}");

            _settingsService.NotifyChanged(backdropChanged
                ? nameof(AppSettings.BackdropType)
                : nameof(AppSettings.OnlineVideoUrl));
        }
        catch (OperationCanceledException)
        {
            VideoWallpaperLog.Info("UI", "Cancel", $"Search #{sid} cancelled");
            if (ReferenceEquals(_onlineVideoCts, cts))
            {
                HasOnlineVideoError = false;
                OnlineVideoStatusText = string.Empty;
            }
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "PersonalizeSettingsViewModel.SearchOnlineVideo", "UI", "Failed", $"Search #{sid}  url={VideoWallpaperLog.SummarizeUrl(trimmedUrl)}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_onlineVideoCts, cts))
            {
                HasOnlineVideoError = true;
                OnlineVideoStatusText = OnlineVideoResolveErrorText;
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _onlineVideoCts, null, cts), cts))
            {
                IsResolvingOnlineVideo = false;
            }

            cts.Dispose();
        }
    }

    public void SelectHistoryItem(OnlineVideoHistoryRow row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Url)) return;

        CancelPendingOnlineVideoResolve();
        IsResolvingOnlineVideo = false;
        HasOnlineVideoError = false;
        OnlineVideoStatusText = string.Empty;

        var current = _settingsService.Current;
        bool backdropChanged = !string.Equals(current.BackdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);
        current.OnlineVideoUrl = row.Url;
        current.BackdropType = "OnlineVideo";
        SelectBackdropModeSilently("OnlineVideo");
        UpdateActiveHistoryMarkers(row.Url);

        VideoWallpaperLog.Section("History Select (OnlineVideo)");
        VideoWallpaperLog.Info("UI", "History", $"url={VideoWallpaperLog.SummarizeUrl(row.Url)}  backdropChanged={backdropChanged}");

        _settingsService.NotifyChanged(backdropChanged
            ? nameof(AppSettings.BackdropType)
            : nameof(AppSettings.OnlineVideoUrl));
    }

    public void RemoveHistoryItem(OnlineVideoHistoryRow row)
    {
        if (row is null) return;

        var current = _settingsService.Current;
        current.OnlineVideoHistory?.RemoveAll(item =>
            string.Equals(item.Url, row.Url, StringComparison.OrdinalIgnoreCase));

        OnlineVideoHistory.Remove(row);
        OnPropertyChanged(nameof(HasOnlineVideoHistory));
        _settingsService.Save();
    }

    public void CancelPendingOnlineVideoResolve()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _onlineVideoCts, null);
        if (previous is not null)
        {
            Safe.TryIgnore(previous.Cancel, "PersonalizeSettingsViewModel.CancelOnlineVideo");
            if (!HasOnlineVideoError)
            {
                OnlineVideoStatusText = string.Empty;
            }
        }

        IsResolvingOnlineVideo = false;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _onlineVideoCts, null);
        if (cts is not null)
        {
            Safe.TryIgnore(cts.Cancel, "PersonalizeSettingsViewModel.Dispose.Cancel");
            cts.Dispose();
        }
    }

    private void SyncOnlineVideoHistory()
    {
        var current = _settingsService.Current;
        var items = current.OnlineVideoHistory;

        OnlineVideoHistory.Clear();
        if (items is not null)
        {
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Url)) continue;
                string title = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;
                bool isActive = string.Equals(item.Url, current.OnlineVideoUrl, StringComparison.OrdinalIgnoreCase);
                OnlineVideoHistory.Add(new OnlineVideoHistoryRow(item.Url, title, isActive));
            }
        }

        OnPropertyChanged(nameof(HasOnlineVideoHistory));
    }

    private void UpdateActiveHistoryMarkers(string? activeUrl)
    {
        foreach (var entry in OnlineVideoHistory)
        {
            entry.IsActive = !string.IsNullOrWhiteSpace(activeUrl) &&
                             string.Equals(entry.Url, activeUrl, StringComparison.OrdinalIgnoreCase);
        }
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
        if (!HasOnlineVideoError && !IsResolvingOnlineVideo)
        {
            OnlineVideoStatusText = string.Empty;
        }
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
