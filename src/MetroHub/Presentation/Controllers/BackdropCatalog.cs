using System;
using System.Collections.Generic;
using System.Globalization;
using MetroHub.Core.Models;

namespace MetroHub.Presentation.Controllers;

public sealed record BackdropModeOption(string BackdropType, string Label);
public sealed record BackdropShaderPreset(string Id, string Label);
public sealed record WallpaperDimPresetOption(string Id, string Label);
public sealed record WallpaperOverlayOption(string Id, string Label);
public sealed record SlideshowIntervalOption(int Minutes, string Label);
public sealed record OnlineVideoQualityOption(int MaxHeight, string Label);

/// <summary>
/// Shared catalog of backdrop modes, live shader presets, dimming levels, and overlay effects.
/// </summary>
public static class BackdropCatalog
{
    public static IReadOnlyList<BackdropModeOption> Modes { get; } =
    [
        new("Mica", "Mica"),
        new("Acrylic", "Acrylic"),
        new("DesktopWallpaper", "Desktop Wallpaper"),
        new("BingDaily", "Bing Daily"),
        new("SpotlightDaily", "Windows Spotlight"),
        new("Wallpaper", "Custom Picture / Video"),
        new("Slideshow", "Slideshow"),
        new("OnlineVideo", "Online Video"),
        new("LiveShader", "Live Shader")
    ];

    public static IReadOnlyList<OnlineVideoQualityOption> OnlineVideoQualities { get; } =
    [
        new(720, "720p"),
        new(1080, "1080p"),
        new(1440, "2K"),
        new(2160, "4K")
    ];

    public static string FormatOnlineVideoQualityLabel(int height) => height switch
    {
        >= 2160 => "4K",
        1440 => "2K",
        > 0 => string.Create(CultureInfo.InvariantCulture, $"{height}p"),
        _ => "Auto"
    };

    public static int NormalizeOnlineVideoHeight(int height) => height switch
    {
        720 => 720,
        1440 => 1440,
        2160 => 2160,
        _ => 1080
    };

    public static IReadOnlyList<SlideshowIntervalOption> SlideshowIntervals { get; } =
    [
        new(1, "1 minute"),
        new(10, "10 minutes"),
        new(30, "30 minutes"),
        new(60, "1 hour"),
        new(360, "6 hours"),
        new(1440, "1 day")
    ];

    public static int NormalizeSlideshowIntervalMinutes(int minutes)
    {
        foreach (var option in SlideshowIntervals)
        {
            if (option.Minutes == minutes) return minutes;
        }
        return 30;
    }

    public static IReadOnlyList<BackdropShaderPreset> ShaderPresets { get; } =
    [
        new("Starfield", "Starfield"),
        new("DeepSpace", "Deep Space"),
        new("CyberTunnel", "Cyber Tunnel"),
        new("FluidWaves", "Fluid Waves"),
        new("NeonClock", "Neon Clock"),
        new("Circuit", "Circuit"),
        new("Ether", "Ether"),
        new("SmokeFog", "Smoke & Fog"),
        new("Kaliset", "Kaliset"),
        new("KoiPond", "Koi Pond"),
        new("Ink", "Ink Flow"),
        new("WaterCaustics", "Water Caustics"),
        new("Plasma", "Plasma"),
        new("AutumnLeaves", "Autumn Leaves"),
        new("Pebbles_Rose", "Pebbles — Rose"),
        new("Pebbles_Amber", "Pebbles — Amber"),
        new("Pebbles_Ice", "Pebbles — Ice"),
        new("Pebbles_Obsidian", "Pebbles — Obsidian"),
        new("Pebbles_Rerank", "Pebbles — Violet Neon"),
        new("Pebbles_Translate", "Pebbles — Teal Coral"),
        new("Spectrum_NorthSmall", "Light Spectrum — Aurora"),
        new("Spectrum_Prism", "Light Spectrum — Prism"),
        new("Spectrum_Sunset", "Light Spectrum — Sunset"),
        new("Meadow_Dynamic", "Meadow — Daylight Cycle (Auto)"),
        new("Meadow_Summer", "Meadow — Summer"),
        new("Meadow_Cottage", "Meadow — Cottage (Golden Hour)"),
        new("Meadow_PaleBlue", "Meadow — Pale Blue"),
        new("Meadow_Lonely", "Meadow — Lonely (Foggy)"),
        new("Meadow_Night", "Meadow — Night (Stars)"),
        new("Meadow_Mono", "Meadow — Black & White"),
        new("Earth_Realtime", "Planets — Earth (Live Day & Night)"),
        new("Earth_Cinematic", "Planets — Earth (Spinning)"),
        new("Mars", "Planets — Mars"),
        new("Jupiter", "Planets — Jupiter"),
        new("Venus", "Planets — Venus"),
        new("Mercury", "Planets — Mercury"),
        new("Moon", "Planets — Moon")
    ];

    public static IReadOnlyList<WallpaperDimPresetOption> DimPresets { get; } =
    [
        new("Light", "Light"),
        new("Balanced", "Medium"),
        new("Heavy", "Heavy")
    ];

    public static double GetDimOpacity(AppSettings settings, string? presetId)
    {
        if (string.Equals(presetId, "Light", StringComparison.OrdinalIgnoreCase))
            return settings.WallpaperDimLight;
        if (string.Equals(presetId, "Heavy", StringComparison.OrdinalIgnoreCase))
            return settings.WallpaperDimHeavy;
        return settings.WallpaperDimBalanced;
    }

    public static string NormalizeDimPreset(string? presetId)
    {
        if (string.Equals(presetId, "Light", StringComparison.OrdinalIgnoreCase)) return "Light";
        if (string.Equals(presetId, "Heavy", StringComparison.OrdinalIgnoreCase)) return "Heavy";
        return "Balanced";
    }

    public static IReadOnlyList<WallpaperOverlayOption> OverlayEffects { get; } =
    [
        new("None", "None"),
        new("RainyGlass", "Rainy Glass")
    ];

    public static string NormalizeShaderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "Starfield";

        return id switch
        {
            var s when s.Equals("Pebbles", StringComparison.OrdinalIgnoreCase) => "Pebbles_Rose",
            var s when s.Equals("Spectrum", StringComparison.OrdinalIgnoreCase) => "Spectrum_NorthSmall",
            var s when s.Equals("Meadow", StringComparison.OrdinalIgnoreCase) => "Meadow_Dynamic",
            var s when s.Equals("Meadow_BlackAndWhite", StringComparison.OrdinalIgnoreCase) => "Meadow_Mono",
            var s when s.Equals("Earth", StringComparison.OrdinalIgnoreCase) || s.Equals("Planet_Procedural", StringComparison.OrdinalIgnoreCase) => "Earth_Cinematic",
            _ => id
        };
    }
}
