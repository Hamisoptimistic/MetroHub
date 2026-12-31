namespace MetroHub.Core.Models;

public sealed record OnlineVideoHistoryItem(string Url, string Title, string? ThumbnailUrl = null, string? Duration = null, string? Channel = null, bool IsLive = false, bool IsAudioOnly = false, int? PreferredHeight = null);

public sealed class AppSettings
{
    public uint HotkeyModifiers { get; set; } = 0x0002; // MOD_CONTROL
    public uint HotkeyKey { get; set; } = 0xC0;         // VK_OEM_3 (~)
    public string HotkeyDisplayString { get; set; } = "Ctrl + `";

    public string BackdropType { get; set; } = "Mica"; // Mica, MicaAlt, Acrylic, DesktopWallpaper, Wallpaper, Slideshow, BingDaily, SpotlightDaily, LiveShader
    public string? CustomWallpaperPath { get; set; }
    public string? SlideshowFolderPath { get; set; }
    public bool SlideshowIncludeSubfolders { get; set; }
    public int SlideshowIntervalMinutes { get; set; } = 30; // 1, 10, 30, 60, 360, 1440
    public bool SlideshowShuffle { get; set; } = true;
    public string? SlideshowCurrentPath { get; set; }
    public DateTime? SlideshowLastChangedUtc { get; set; }
    public string? OnlineVideoUrl { get; set; }
    public string? OnlineVideoSearchSource { get; set; }
    public int OnlineVideoMaxHeight { get; set; } = 1080;
    public double OnlineVideoVolume { get; set; } = 1.0;
    public bool ShowMediaControlOverlay { get; set; } = true;
    public List<OnlineVideoHistoryItem> OnlineVideoHistory { get; set; } = new();
    public DateTime? YtDlpLastUpdatedUtc { get; set; }
    public double WallpaperDimOpacity { get; set; } = 0.70; // Active dim opacity synced with WallpaperDimPreset
    public string WallpaperDimPreset { get; set; } = "Balanced"; // Light, Balanced, Heavy
    public double WallpaperDimLight { get; set; } = 0.50;
    public double WallpaperDimBalanced { get; set; } = 0.70;
    public double WallpaperDimHeavy { get; set; } = 0.85;
    public bool WallpaperParallax { get; set; } = true;
    public string WallpaperEffect { get; set; } = "None"; // None, Starfield, CyberTunnel, FluidWaves, etc.
    public string WallpaperOverlayEffect { get; set; } = "None"; // None, RainyGlass, etc. (applied over static/daily/custom wallpapers)
    
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public bool EnableSmoothScrolling { get; set; } = true;
    public bool CloseOnLaunch { get; set; } = true;
    public bool DismissOnDeactivate { get; set; } = true;

    public double AcrylicOpacity { get; set; } = 0.60;
    public int TileCornerRadius { get; set; } = 2; // 0 (Metro Sharp), 2 (Subtle Edge), 4 (Medium), 8 (Fluent Rounded)
    public string DefaultTileSize { get; set; } = "Medium"; // Small, Medium, Wide
    public string EdgeHighlightStyle { get; set; } = "White"; // White, SystemAccent
    public bool DefaultColourfulTiles { get; set; }
    public bool EnableTileHoverGlow { get; set; } = true;
    public bool EnableWidgetHoverGlow { get; set; }
    public bool ShowRunningAppIndicators { get; set; } = true;

    public bool SidebarAutoHide { get; set; }
    public bool SidebarPinned { get; set; } = true;
    public List<SidebarShortcutItem> SidebarShortcuts { get; set; } = SidebarShortcutItem.CreateDefaultList();

    public bool ShowWorkspacesButton { get; set; } = true;
    public bool ShowTopWorkspaceIndicator { get; set; }
    public bool ShowAddShortcutButton { get; set; } = true;
    public bool ShowPowerButton { get; set; } = true;
    public bool ShowRecentApps { get; set; } = true;

    public bool BrowserExtensionCompanionEnabled { get; set; } = true;
    public bool EnableGroupOpenAllButton { get; set; } = true;
    public RecentItemsViewMode RecentViewMode { get; set; } = RecentItemsViewMode.Grid;
    public DrawerDensity DrawerDensity { get; set; } = DrawerDensity.Relaxed;
    public bool OpenDrawerOnSearchHover { get; set; }
    public SearchSettings Search { get; set; } = new();
}

public enum DrawerDensity
{
    Compact,
    Relaxed
}

public enum RecentItemsViewMode
{
    List,
    Grid
}
