namespace MetroHub.Widgets.Catalog.Weather;

public enum WeatherBackgroundStyle
{
    AmbientGlow,
    None
}

public sealed class WeatherWidgetSettings
{
    public bool IsFahrenheit { get; set; }
    public bool IsAutoLocation { get; set; } = true;
    public string? CustomCity { get; set; }
    public string? CustomLocationSubtitle { get; set; }
    public double? CustomLatitude { get; set; }
    public double? CustomLongitude { get; set; }
    public WeatherBackgroundStyle BackgroundStyle { get; set; } = WeatherBackgroundStyle.AmbientGlow;

    // Backward compatibility for existing serialized JSON
    public bool? IsAmbientGlowEnabled { get; set; }
}
