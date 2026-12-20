using System.IO;
using System.Text.Json;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using Xunit;

namespace MetroHub.Tests;

public class AppSettingsTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void AppSettings_DefaultConstructor_HasExpectedFluentDefaults()
    {
        var settings = new AppSettings();

        Assert.Equal(2, settings.TileCornerRadius);
        Assert.Equal(0.60, settings.AcrylicOpacity, 2);
        Assert.Equal("Mica", settings.BackdropType);
        Assert.Equal("None", settings.WallpaperEffect);
        Assert.Equal("None", settings.WallpaperOverlayEffect);
        Assert.False(settings.SidebarAutoHide);
        Assert.True(settings.SidebarPinned);
        Assert.True(settings.ShowRunningAppIndicators);
        Assert.True(settings.ShowWorkspacesButton);
        Assert.False(settings.ShowTopWorkspaceIndicator);
        Assert.True(settings.ShowAddShortcutButton);
        Assert.True(settings.ShowPowerButton);
        Assert.True(settings.ShowRecentApps);
        Assert.True(settings.CloseOnLaunch);
        Assert.True(settings.DismissOnDeactivate);
        Assert.False(settings.StartMinimized);
        Assert.False(settings.LaunchAtStartup);
        Assert.True(settings.EnableSmoothScrolling);
        Assert.Null(settings.OnlineVideoUrl);
        Assert.Equal(1080, settings.OnlineVideoMaxHeight);
        Assert.NotNull(settings.OnlineVideoHistory);
        Assert.Empty(settings.OnlineVideoHistory);
        Assert.Null(settings.YtDlpLastUpdatedUtc);
        Assert.NotNull(settings.SidebarShortcuts);
        Assert.NotEmpty(settings.SidebarShortcuts);
    }

    [Fact]
    public void AppSettings_JsonRoundtrip_PreservesAllFields()
    {
        var original = new AppSettings
        {
            HotkeyModifiers = 0x0001, // MOD_ALT
            HotkeyKey = 0x41,         // 'A'
            HotkeyDisplayString = "Alt + A",
            BackdropType = "Acrylic",
            CustomWallpaperPath = @"C:\Wallpapers\custom.png",
            WallpaperDimOpacity = 0.85,
            WallpaperParallax = false,
            WallpaperEffect = "Blur",
            WallpaperOverlayEffect = "RainyGlass",
            LaunchAtStartup = true,
            StartMinimized = true,
            EnableSmoothScrolling = false,
            CloseOnLaunch = false,
            DismissOnDeactivate = false,
            AcrylicOpacity = 0.90,
            TileCornerRadius = 4,
            ShowRunningAppIndicators = false,
            ShowTopWorkspaceIndicator = true,
            SidebarAutoHide = false,
            SidebarPinned = true
        };

        string json = JsonSerializer.Serialize(original, s_jsonOptions);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json, s_jsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.HotkeyModifiers, deserialized.HotkeyModifiers);
        Assert.Equal(original.HotkeyKey, deserialized.HotkeyKey);
        Assert.Equal(original.HotkeyDisplayString, deserialized.HotkeyDisplayString);
        Assert.Equal(original.BackdropType, deserialized.BackdropType);
        Assert.Equal(original.CustomWallpaperPath, deserialized.CustomWallpaperPath);
        Assert.Equal(original.WallpaperDimOpacity, deserialized.WallpaperDimOpacity, 2);
        Assert.Equal(original.WallpaperParallax, deserialized.WallpaperParallax);
        Assert.Equal(original.WallpaperEffect, deserialized.WallpaperEffect);
        Assert.Equal(original.WallpaperOverlayEffect, deserialized.WallpaperOverlayEffect);
        Assert.Equal(original.LaunchAtStartup, deserialized.LaunchAtStartup);
        Assert.Equal(original.StartMinimized, deserialized.StartMinimized);
        Assert.False(deserialized.EnableSmoothScrolling);
        Assert.Equal(original.CloseOnLaunch, deserialized.CloseOnLaunch);
        Assert.Equal(original.DismissOnDeactivate, deserialized.DismissOnDeactivate);
        Assert.Equal(original.AcrylicOpacity, deserialized.AcrylicOpacity, 2);
        Assert.Equal(original.TileCornerRadius, deserialized.TileCornerRadius);
        Assert.False(deserialized.ShowRunningAppIndicators);
        Assert.True(deserialized.ShowTopWorkspaceIndicator);
        Assert.Equal(original.SidebarAutoHide, deserialized.SidebarAutoHide);
        Assert.Equal(original.SidebarPinned, deserialized.SidebarPinned);
    }

    [Fact]
    public void AppSettings_PartialJsonDeserialization_RetainsDefaultsForMissingFields()
    {
        // Simulate legacy JSON with removed ThemeMode key and BackdropType
        string legacyJson = """
        {
            "ThemeMode": "Light",
            "BackdropType": "DesktopWallpaper"
        }
        """;

        var settings = JsonSerializer.Deserialize<AppSettings>(legacyJson, s_jsonOptions);

        Assert.NotNull(settings);
        Assert.Equal("DesktopWallpaper", settings.BackdropType);
        
        // Missing fields should fall back to default property initializers
        Assert.Equal(2, settings.TileCornerRadius);
        Assert.Equal(0.60, settings.AcrylicOpacity, 2);
        Assert.Equal("None", settings.WallpaperEffect);
        Assert.Equal("None", settings.WallpaperOverlayEffect);
        Assert.True(settings.EnableSmoothScrolling);
        Assert.Null(settings.OnlineVideoUrl);
        Assert.Equal(1080, settings.OnlineVideoMaxHeight);
        Assert.NotNull(settings.OnlineVideoHistory);
        Assert.Empty(settings.OnlineVideoHistory);
        Assert.Null(settings.YtDlpLastUpdatedUtc);
        Assert.NotNull(settings.SidebarShortcuts);
    }

    [Fact]
    public void AppSettings_SidebarShortcuts_InitializesWithDefaultsWhenNullOrEmpty()
    {
        string emptyShortcutsJson = """
        {
            "BackdropType": "Mica",
            "SidebarShortcuts": []
        }
        """;

        var settings = JsonSerializer.Deserialize<AppSettings>(emptyShortcutsJson, s_jsonOptions);
        Assert.NotNull(settings);

        // Mimic StorageService.LoadSettings() safety check
        if (settings.SidebarShortcuts == null || settings.SidebarShortcuts.Count == 0)
        {
            settings.SidebarShortcuts = SidebarShortcutItem.CreateDefaultList();
        }

        Assert.NotEmpty(settings.SidebarShortcuts);
        Assert.Contains(settings.SidebarShortcuts, s => s.Id == "default_explorer");
    }

    [Theory]
    [InlineData(0)] // Metro Sharp
    [InlineData(2)] // Subtle Edge
    [InlineData(4)] // Medium
    [InlineData(8)] // Fluent Rounded
    public void AppSettings_TileCornerRadius_AcceptsDesignTokens(int cornerRadius)
    {
        var settings = new AppSettings { TileCornerRadius = cornerRadius };
        Assert.Equal(cornerRadius, settings.TileCornerRadius);
    }

    [Fact]
    public void AppSettings_OnlineVideoSettings_RoundtripPreservesValues()
    {
        var updatedAt = new DateTime(2026, 12, 10, 14, 30, 0, DateTimeKind.Utc);
        var original = new AppSettings
        {
            BackdropType = "OnlineVideo",
            OnlineVideoUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            OnlineVideoMaxHeight = 2160,
            OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "Test Video"),
                new OnlineVideoHistoryItem("https://cdn.example.com/loop.mp4", "loop")
            ],
            YtDlpLastUpdatedUtc = updatedAt
        };

        string json = JsonSerializer.Serialize(original, s_jsonOptions);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json, s_jsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal("OnlineVideo", deserialized.BackdropType);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", deserialized.OnlineVideoUrl);
        Assert.Equal(2160, deserialized.OnlineVideoMaxHeight);
        Assert.Equal(2, deserialized.OnlineVideoHistory.Count);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", deserialized.OnlineVideoHistory[0].Url);
        Assert.Equal("Test Video", deserialized.OnlineVideoHistory[0].Title);
        Assert.Equal("https://cdn.example.com/loop.mp4", deserialized.OnlineVideoHistory[1].Url);
        Assert.Equal("loop", deserialized.OnlineVideoHistory[1].Title);
        Assert.Equal(updatedAt, deserialized.YtDlpLastUpdatedUtc);
    }

    [Fact]
    public void AppSettings_OnlineVideoHistoryItem_RoundtripsExtendedMetadataAndDefaultsLegacyEntries()
    {
        var original = new AppSettings
        {
            OnlineVideoHistory =
            [
                new OnlineVideoHistoryItem(
                    "https://www.youtube.com/watch?v=live123",
                    "Tokyo Rain — 雨",
                    ThumbnailUrl: "https://i.ytimg.com/vi/live123/hqdefault.jpg",
                    Duration: "12:34",
                    Channel: "Ambient Studio",
                    IsLive: true)
            ]
        };

        string json = JsonSerializer.Serialize(original, s_jsonOptions);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json, s_jsonOptions);

        Assert.NotNull(deserialized);
        OnlineVideoHistoryItem roundtripped = Assert.Single(deserialized.OnlineVideoHistory);
        Assert.Equal("https://www.youtube.com/watch?v=live123", roundtripped.Url);
        Assert.Equal("Tokyo Rain — 雨", roundtripped.Title);
        Assert.Equal("https://i.ytimg.com/vi/live123/hqdefault.jpg", roundtripped.ThumbnailUrl);
        Assert.Equal("12:34", roundtripped.Duration);
        Assert.Equal("Ambient Studio", roundtripped.Channel);
        Assert.True(roundtripped.IsLive);

        const string legacyJson = """
        {
            "OnlineVideoHistory": [
                { "Url": "https://youtu.be/legacy", "Title": "Legacy Entry" }
            ]
        }
        """;

        var legacySettings = JsonSerializer.Deserialize<AppSettings>(legacyJson, s_jsonOptions);
        Assert.NotNull(legacySettings);
        OnlineVideoHistoryItem legacyItem = Assert.Single(legacySettings.OnlineVideoHistory);
        Assert.Equal("https://youtu.be/legacy", legacyItem.Url);
        Assert.Equal("Legacy Entry", legacyItem.Title);
        Assert.Null(legacyItem.ThumbnailUrl);
        Assert.Null(legacyItem.Duration);
        Assert.Null(legacyItem.Channel);
        Assert.False(legacyItem.IsLive);
    }
}
