using MetroHub.Core.Models;
using MetroHub.Core.Services;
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
}
