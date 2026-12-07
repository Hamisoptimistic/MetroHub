using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MetroHub.Core;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Widgets.Catalog.Weather.Services;
using MetroHub.Presentation.Messaging;
using MetroHub.Widgets.Serialization;

namespace MetroHub.Widgets.Catalog.Weather;

public sealed partial class WeatherWidgetViewModel : WidgetViewModelBase, IWidgetActionHandler, IWidgetContextMenuProvider
{
    private static readonly TimeSpan BackgroundPollingInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ResumeThreshold = TimeSpan.FromMinutes(15);

    private readonly WeatherService _weatherService = new();
    private CancellationTokenSource? _cts;
    private Task? _refreshLoopTask;
    private int _isFetching;
    private DateTime _lastFetchTime = DateTime.MinValue;

    private WeatherWidgetSettings _settings = new();
    private WeatherCacheEntry? _latestData;

    // Observable UI properties
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCityName))]
    [NotifyPropertyChangedFor(nameof(FullLocationDisplay))]
    private string _cityName = "Locating...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullLocationDisplay))]
    private string _locationSubtitle = string.Empty;

    [ObservableProperty]
    private string _conditionText = "Updating...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WeatherIconSource))]
    private string _weatherIconName = "partly-cloudy-day";

    public ImageSource WeatherIconSource => WeatherIcons.Get(WeatherIconName);

    [ObservableProperty]
    private string _temperatureText = "--°";

    [ObservableProperty]
    private string _feelsLikeShortText = "--°";

    [ObservableProperty]
    private string _humidityText = "--%";

    [ObservableProperty]
    private string _windSpeedText = "-- km/h";

    [ObservableProperty]
    private string _precipitationText = "0%";

    [ObservableProperty]
    private string _aqiText = "--";

    [ObservableProperty]
    private string _aqiCategoryText = "AQI --";

    [ObservableProperty]
    private SolidColorBrush _aqiBrush = WeatherPalettes.AqiPalette[AqiCategory.Good].Brush;


    [ObservableProperty]
    private string _highTempText = "--°";

    [ObservableProperty]
    private string _lowTempText = "--°";

    [ObservableProperty]
    private string _uvIndexText = "--";

    [ObservableProperty]
    private double _uvIndexValue;

    [ObservableProperty]
    private string _uvCategoryText = "UV --";

    [ObservableProperty]
    private SolidColorBrush _uvBrush = WeatherPalettes.UvPalette[UvCategory.Low].Brush;

    [ObservableProperty]
    private int _precipitationProbability;

    [ObservableProperty]
    private string _precipitationProbabilityText = "0%";

    [ObservableProperty]
    private Brush _ambientGlowBrush = WeatherPalettes.CloudyGlow;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    public bool IsFahrenheit => _settings.IsFahrenheit;
    public bool IsAutoLocation => _settings.IsAutoLocation;
    public string? CustomCity => _settings.CustomCity;
    public string? CustomLocationSubtitle => _settings.CustomLocationSubtitle;
    public WeatherBackgroundStyle BackgroundStyle => _settings.BackgroundStyle;
    public bool IsAmbientGlowEnabled => _settings.BackgroundStyle == WeatherBackgroundStyle.AmbientGlow;
    public bool HasCityName => !LocationService.IsPlaceholderCity(CityName);

    public string FullLocationDisplay
    {
        get
        {
            string? city = !LocationService.IsPlaceholderCity(CityName)
                ? CityName
                : (!_settings.IsAutoLocation ? _settings.CustomCity : null);
            string? sub = !string.IsNullOrWhiteSpace(LocationSubtitle)
                ? LocationSubtitle
                : (!_settings.IsAutoLocation ? _settings.CustomLocationSubtitle : null);
            return LocationService.FormatFullLocation(city, sub);
        }
    }

    // Responsive sizing flags
    public bool IsWide => Model.SpanX <= 4 && Model.SpanY <= 2;
    public bool IsSquareLarge => Model.SpanX == 4 && Model.SpanY >= 3;
    public bool IsBanner => Model.SpanX == 8 && Model.SpanY == 2;

    public override IReadOnlyList<WidgetSize> AllowedSizes { get; } = new List<WidgetSize>
    {
        WidgetSize.Wide,      // 4x2 (Default)
        WidgetSize.Large,     // 4x4
        WidgetSize.Banner     // 8x2
    };

    public WeatherWidgetViewModel(TileModel model) : base(model)
    {
        Model.PropertyChanged += OnModelPropertyChanged;

        // Load persisted settings
        LoadSettings(model.SettingsJson);

        // Pre-populate with cached disk data instantly
        var cached = _weatherService.GetCachedWeather();
        if (cached != null)
        {
            _latestData = cached;
            _lastFetchTime = cached.TimestampUtc;
            ApplyWeatherToUi(cached);
        }

        // Start 30-minute background timer (paused when hidden)
        Resume();
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TileModel.SpanX) or nameof(TileModel.SpanY))
        {
            OnPropertyChanged(nameof(IsWide));
            OnPropertyChanged(nameof(IsSquareLarge));
            OnPropertyChanged(nameof(IsBanner));
        }
    }

    protected override void LoadSettings(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return;
        try
        {
            var parsed = WidgetSerializer.Deserialize<WeatherWidgetSettings>(settingsJson);
            if (parsed != null)
            {
                _settings = parsed;
                if (_settings.IsAmbientGlowEnabled == true)
                {
                    _settings.BackgroundStyle = WeatherBackgroundStyle.AmbientGlow;
                }
                else if (_settings.IsAmbientGlowEnabled == false)
                {
                    _settings.BackgroundStyle = WeatherBackgroundStyle.None;
                }
                else if (!Enum.IsDefined(_settings.BackgroundStyle))
                {
                    _settings.BackgroundStyle = WeatherBackgroundStyle.AmbientGlow;
                }

                OnPropertyChanged(nameof(IsFahrenheit));
                OnPropertyChanged(nameof(IsAutoLocation));
                OnPropertyChanged(nameof(CustomCity));
                OnPropertyChanged(nameof(CustomLocationSubtitle));
                OnPropertyChanged(nameof(FullLocationDisplay));
                OnPropertyChanged(nameof(BackgroundStyle));
                OnPropertyChanged(nameof(IsAmbientGlowEnabled));
                if (!IsAmbientGlowEnabled)
                {
                    AmbientGlowBrush = System.Windows.Media.Brushes.Transparent;
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherWidgetViewModel.LoadSettings");
        }
    }

    public void SetStyle(WeatherBackgroundStyle style)
    {
        if (_settings.BackgroundStyle == style) return;
        _settings.BackgroundStyle = style;
        _settings.IsAmbientGlowEnabled = (style == WeatherBackgroundStyle.AmbientGlow);
        SaveSettings();
        OnPropertyChanged(nameof(BackgroundStyle));
        OnPropertyChanged(nameof(IsAmbientGlowEnabled));

        if (_latestData != null)
        {
            ApplyWeatherToUi(_latestData);
        }
        else
        {
            AmbientGlowBrush = IsAmbientGlowEnabled ? WeatherPalettes.CloudyGlow : System.Windows.Media.Brushes.Transparent;
        }
    }

    public void SetAmbientGlow(bool enabled) => SetStyle(enabled ? WeatherBackgroundStyle.AmbientGlow : WeatherBackgroundStyle.None);

    public override void SaveSettings()
    {
        try
        {
            Model.SettingsJson = WidgetSerializer.Serialize(_settings);
            NotifySettingsChanged();
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherWidgetViewModel.SaveSettings");
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        var token = _cts?.Token ?? CancellationToken.None;
        await FetchWeatherCoreAsync(forceRefresh: true, token).ConfigureAwait(false);
    }

    [RelayCommand]
    public void ToggleUnits()
    {
        _settings.IsFahrenheit = !_settings.IsFahrenheit;
        SaveSettings();
        OnPropertyChanged(nameof(IsFahrenheit));

        if (_latestData != null)
        {
            ApplyWeatherToUi(_latestData);
        }
    }

    public void OnPrimaryAction() => ToggleUnits();

    public IEnumerable<Control> GetContextMenuItems()
    {
        yield return WidgetMenu.Item("Change Location...", SymbolRegular.Location24, () =>
            WeakReferenceMessenger.Default.Send(new ShowModalDialogRequestMessage(owner => Presentation.Controls.WeatherLocationDialog.Show(owner, this))));
        yield return WidgetMenu.Submenu("Temperature Units", SymbolRegular.Temperature24,
            WidgetMenu.Item("Celsius (°C)", () => { if (IsFahrenheit) ToggleUnits(); }, isCheckable: true, isChecked: !IsFahrenheit),
            WidgetMenu.Item("Fahrenheit (°F)", () => { if (!IsFahrenheit) ToggleUnits(); }, isCheckable: true, isChecked: IsFahrenheit));
        yield return WidgetMenu.Submenu("Style", SymbolRegular.Color24,
            WidgetMenu.Item("Weather glow", () => SetStyle(WeatherBackgroundStyle.AmbientGlow), isCheckable: true, isChecked: BackgroundStyle == WeatherBackgroundStyle.AmbientGlow),
            WidgetMenu.Item("None", () => SetStyle(WeatherBackgroundStyle.None), isCheckable: true, isChecked: BackgroundStyle == WeatherBackgroundStyle.None));
        yield return WidgetMenu.Divider();
        yield return WidgetMenu.Item("Refresh Weather", SymbolRegular.ArrowSync24, () => RefreshAsync().FireAndForget("WeatherWidgetViewModel.RefreshMenu"));
    }

    public async Task<bool> SetCustomCityAsync(string cityName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cityName)) return false;

        var token = _cts?.Token ?? cancellationToken;
        var location = await _weatherService.Location.SearchCityAsync(cityName.Trim(), token).ConfigureAwait(false);
        if (location == null) return false;

        _settings.IsAutoLocation = false;
        _settings.CustomCity = location.City;
        _settings.CustomLocationSubtitle = string.IsNullOrWhiteSpace(location.Subtitle) ? null : location.Subtitle;
        _settings.CustomLatitude = location.Latitude;
        _settings.CustomLongitude = location.Longitude;
        SaveSettings();

        OnPropertyChanged(nameof(IsAutoLocation));
        OnPropertyChanged(nameof(CustomCity));
        OnPropertyChanged(nameof(CustomLocationSubtitle));
        OnPropertyChanged(nameof(FullLocationDisplay));

        await FetchWeatherCoreAsync(forceRefresh: true, token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetCustomLocationAsync(string cityName, double latitude, double longitude, string? subtitle = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cityName)) return false;

        _settings.IsAutoLocation = false;
        _settings.CustomCity = cityName.Trim();
        _settings.CustomLocationSubtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
        _settings.CustomLatitude = Math.Round(latitude, 4);
        _settings.CustomLongitude = Math.Round(longitude, 4);
        SaveSettings();

        OnPropertyChanged(nameof(IsAutoLocation));
        OnPropertyChanged(nameof(CustomCity));
        OnPropertyChanged(nameof(CustomLocationSubtitle));
        OnPropertyChanged(nameof(FullLocationDisplay));

        var token = _cts?.Token ?? cancellationToken;
        await FetchWeatherCoreAsync(forceRefresh: true, token).ConfigureAwait(false);
        return true;
    }

    public async Task UseAutoLocationAsync(CancellationToken cancellationToken = default)
    {
        _settings.IsAutoLocation = true;
        _settings.CustomCity = null;
        _settings.CustomLocationSubtitle = null;
        _settings.CustomLatitude = null;
        _settings.CustomLongitude = null;
        SaveSettings();

        OnPropertyChanged(nameof(IsAutoLocation));
        OnPropertyChanged(nameof(CustomCity));
        OnPropertyChanged(nameof(CustomLocationSubtitle));
        OnPropertyChanged(nameof(FullLocationDisplay));

        var token = _cts?.Token ?? cancellationToken;
        await FetchWeatherCoreAsync(forceRefresh: true, token).ConfigureAwait(false);
    }

    public override void Resume()
    {
        Pause(); // Clean up existing loop/tokens if resuming

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        // If resume occurs after threshold (15 minutes) or cached city was a placeholder, refresh immediately
        if (_latestData == null ||
            (DateTime.UtcNow - _lastFetchTime) >= ResumeThreshold ||
            LocationService.IsPlaceholderCity(CityName))
        {
            FetchWeatherCoreAsync(forceRefresh: false, token).FireAndForget("WeatherWidgetViewModel.ResumeFetch");
        }

        // Arm 30-minute async periodic loop (zero ThreadPool thread hopping, 0 CPU idle)
        _refreshLoopTask = RunPeriodicRefreshLoopAsync(token);
    }

    public override void Pause()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                Safe.Ignore(ex, "WeatherWidgetViewModel.PauseCts");
            }
            cts.Dispose();
        }
        _refreshLoopTask = null;
    }

    private async Task RunPeriodicRefreshLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(BackgroundPollingInterval);
            while (!token.IsCancellationRequested && await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await FetchWeatherCoreAsync(forceRefresh: false, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            // Expected on Pause
            Safe.Ignore(ex, "WeatherWidgetViewModel.PeriodicLoopCanceled");
        }
    }

    private async Task FetchWeatherCoreAsync(bool forceRefresh, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return;

        // Concurrency guard: prevent simultaneous fetches from manual refresh vs timer tick
        if (Interlocked.CompareExchange(ref _isFetching, 1, 0) != 0)
        {
            return;
        }

        // Silent background refresh: only toggle loading indicator on manual user requests or initial load
        bool shouldShowLoading = forceRefresh || _latestData == null;
        if (shouldShowLoading)
        {
            await SafeDispatchAsync(() =>
            {
                IsLoading = true;
                HasError = false;
            });
        }

        try
        {
            // 1. Resolve Location
            double lat;
            double lon;
            string city;
            string subtitle;

            if (!_settings.IsAutoLocation && _settings.CustomLatitude.HasValue && _settings.CustomLongitude.HasValue)
            {
                lat = _settings.CustomLatitude.Value;
                lon = _settings.CustomLongitude.Value;
                city = _settings.CustomCity ?? "Custom";
                subtitle = _settings.CustomLocationSubtitle ?? string.Empty;
            }
            else
            {
                var loc = await _weatherService.Location.ResolveLocationAsync(token).ConfigureAwait(false);
                lat = loc.Latitude;
                lon = loc.Longitude;
                city = string.IsNullOrWhiteSpace(loc.City) ? "Local" : loc.City;
                subtitle = !string.IsNullOrWhiteSpace(loc.Subtitle) ? loc.Subtitle : loc.Country;
            }

            // 2. Fetch Open-Meteo Data
            var data = await _weatherService.FetchWeatherAsync(lat, lon, city, subtitle, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            if (data != null)
            {
                _latestData = data;
                _lastFetchTime = data.TimestampUtc;

                await SafeDispatchAsync(() =>
                {
                    ApplyWeatherToUi(data);
                    if (shouldShowLoading) IsLoading = false;
                });
            }
            else
            {
                await SafeDispatchAsync(() =>
                {
                    if (shouldShowLoading) IsLoading = false;
                    if (_latestData == null)
                    {
                        HasError = true;
                        ErrorMessage = "Offline / No Data";
                    }
                });
            }
        }
        catch (OperationCanceledException ex)
        {
            // Expected on Pause
            Safe.Ignore(ex, "WeatherWidgetViewModel.FetchCanceled");
        }
        catch (Exception ex)
        {
            Safe.LogThrottled(ex, "WeatherWidgetViewModel.FetchCore");
            await SafeDispatchAsync(() =>
            {
                if (shouldShowLoading) IsLoading = false;
                if (_latestData == null)
                {
                    HasError = true;
                    ErrorMessage = ex.Message;
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref _isFetching, 0);
        }
    }

    private static async Task SafeDispatchAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
        {
            await dispatcher.InvokeAsync(action);
        }
        else
        {
            action();
        }
    }

    private void ApplyWeatherToUi(WeatherCacheEntry entry)
    {
        var current = entry.Forecast?.Current;
        var daily = entry.Forecast?.Daily;
        var hourly = entry.Forecast?.Hourly;
        var aqi = entry.AirQuality?.Current;

        // City & Region
        if (!LocationService.IsPlaceholderCity(entry.City))
        {
            CityName = entry.City;
            LocationSubtitle = !string.IsNullOrWhiteSpace(entry.LocationSubtitle)
                ? entry.LocationSubtitle
                : (!_settings.IsAutoLocation ? _settings.CustomLocationSubtitle ?? string.Empty : string.Empty);
        }
        else if (!_settings.IsAutoLocation && !string.IsNullOrWhiteSpace(_settings.CustomCity))
        {
            CityName = _settings.CustomCity!;
            LocationSubtitle = _settings.CustomLocationSubtitle ?? string.Empty;
        }
        else
        {
            CityName = "Locating...";
            LocationSubtitle = string.Empty;
        }

        if (current != null)
        {
            // Condition info & Ambient glow
            var info = WeatherPalettes.GetConditionInfo(current.WeatherCode, current.IsDay == 1, current.Temperature);
            WeatherIconName = info.IconName;
            ConditionText = info.Description;
            AmbientGlowBrush = IsAmbientGlowEnabled ? info.Glow : System.Windows.Media.Brushes.Transparent;

            // Temperature & Feels-Like
            TemperatureText = FormatTemp(current.Temperature);
            FeelsLikeShortText = FormatTemp(current.ApparentTemperature);

            // Details
            HumidityText = $"{current.RelativeHumidity}%";
            WindSpeedText = $"{Math.Round(current.WindSpeed)} km/h";
            PrecipitationText = $"{current.Precipitation:0.0} mm";

            // UV Index
            double uv = current.UvIndex;
            UvIndexValue = uv;
            var uvCat = WeatherPalettes.GetUvCategory(uv);
            var uvInfo = WeatherPalettes.UvPalette[uvCat];
            UvIndexText = $"{uv:F1}";
            UvCategoryText = $"{uvInfo.Label} ({uv:F1})";
            UvBrush = uvInfo.Brush;
        }

        // Daily High / Low
        if (daily?.TemperatureMax != null && daily.TemperatureMax.Count > 0 &&
            daily?.TemperatureMin != null && daily.TemperatureMin.Count > 0)
        {
            HighTempText = FormatTemp(daily.TemperatureMax[0]);
            LowTempText = FormatTemp(daily.TemperatureMin[0]);
        }

        // AQI
        if (aqi?.UsAqi.HasValue == true)
        {
            int score = aqi.UsAqi.Value;
            var category = WeatherPalettes.GetAqiCategory(score);
            var info = WeatherPalettes.AqiPalette[category];

            AqiText = score.ToString(CultureInfo.InvariantCulture);
            AqiCategoryText = $"AQI {score} · {info.Label}";
            AqiBrush = info.Brush;
        }
        else
        {
            AqiCategoryText = "AQI --";
            AqiText = "--";
        }

        // Precipitation Probability for compact & 4x4 cards (Daily max preferred; hourly fallback for legacy cache)
        if (daily?.PrecipitationProbabilityMax != null && daily.PrecipitationProbabilityMax.Count > 0)
        {
            int precipProb = daily.PrecipitationProbabilityMax[0];
            PrecipitationProbability = precipProb;
            PrecipitationProbabilityText = $"{precipProb}%";
        }
        else if (hourly?.PrecipitationProbability != null && hourly.PrecipitationProbability.Count > 0)
        {
            int precipProb = hourly.PrecipitationProbability[0];
            PrecipitationProbability = precipProb;
            PrecipitationProbabilityText = $"{precipProb}%";
        }
    }

    private string FormatTemp(double tempCelsius)
    {
        if (_settings.IsFahrenheit)
        {
            double fahrenheit = (tempCelsius * 9.0 / 5.0) + 32.0;
            return $"{Math.Round(fahrenheit)}°";
        }
        return $"{Math.Round(tempCelsius)}°";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Model.PropertyChanged -= OnModelPropertyChanged;
            Pause();
            _cts?.Dispose();
            _cts = null;
        }
        base.Dispose(disposing);
    }
}
