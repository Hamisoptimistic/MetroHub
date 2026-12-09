using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Models;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.Views.Settings.ViewModels;

/// <summary>
/// Represents a selectable tile corner preset in Personalize settings.
/// </summary>
public sealed record TileCornerOption(string Label, int Radius);

/// <summary>
/// ViewModel for Pillar 2: Personalize (Themes, Backgrounds, and Geometry).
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

    [ObservableProperty]
    private TileCornerOption _selectedTileCorner;

    [ObservableProperty]
    private bool _enableTileHoverGlow = true;

    [ObservableProperty]
    private bool _enableWidgetHoverGlow;

    [ObservableProperty]
    private bool _defaultColourfulTiles;

    public PersonalizeSettingsViewModel(SettingsService? settingsService = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
        var current = _settingsService.Current;

        _isInitializing = true;
        try
        {
            _selectedTileCorner = FindOption(current.TileCornerRadius);
            _enableTileHoverGlow = current.EnableTileHoverGlow;
            _enableWidgetHoverGlow = current.EnableWidgetHoverGlow;
            _defaultColourfulTiles = current.DefaultColourfulTiles;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private TileCornerOption FindOption(int radius)
    {
        foreach (var option in TileCornerOptions)
        {
            if (option.Radius == radius)
                return option;
        }

        return TileCornerOptions[1]; // Default: Subtle (2px)
    }

    partial void OnSelectedTileCornerChanged(TileCornerOption value)
    {
        if (_isInitializing || value is null) return;
        if (_settingsService.Current.TileCornerRadius == value.Radius) return;

        _settingsService.Current.TileCornerRadius = value.Radius;
        _settingsService.NotifyChanged(nameof(AppSettings.TileCornerRadius));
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
}
