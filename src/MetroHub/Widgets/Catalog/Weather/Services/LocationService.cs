using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using MetroHub.Core;
using MetroHub.Core.Models.Geocoding;
using MetroHub.Core.Services;

namespace MetroHub.Widgets.Catalog.Weather.Services;

public sealed class LocationService
{
    private static string LocationCachePath => AppPaths.ResolveCacheFile("v1_location_cache.json");

    private readonly HttpClient _httpClient;
    private static readonly TimeSpan LocationTtl = TimeSpan.FromDays(7);
    private static LocationCacheEntry? _memoryCachedLocation;

    private static JsonSerializerOptions JsonOptions => WeatherService.JsonOptions;

    public LocationService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    internal static bool IsPlaceholderCity(string? city)
    {
        if (string.IsNullOrWhiteSpace(city)) return true;
        string trimmed = city.Trim();
        return string.Equals(trimmed, "My Location", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Locating...", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Custom", StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatLocationSubtitle(string? region, string? country, string? city = null)
    {
        var parts = new List<string>(2);
        string? reg = string.IsNullOrWhiteSpace(region) ? null : region.Trim();
        string? ctry = string.IsNullOrWhiteSpace(country) ? null : country.Trim();
        string? cty = string.IsNullOrWhiteSpace(city) ? null : city.Trim();

        if (reg != null && !string.Equals(reg, cty, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(reg);
        }
        if (ctry != null && !string.Equals(ctry, reg, StringComparison.OrdinalIgnoreCase) && !string.Equals(ctry, cty, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(ctry);
        }

        return string.Join(", ", parts);
    }

    internal static string FormatFullLocation(string? city, string? subtitle)
    {
        if (IsPlaceholderCity(city)) return string.Empty;
        string cleanCity = city!.Trim();
        if (string.IsNullOrWhiteSpace(subtitle)) return cleanCity;

        string cleanSub = subtitle.Trim();
        if (string.Equals(cleanCity, cleanSub, StringComparison.OrdinalIgnoreCase) ||
            cleanSub.StartsWith(cleanCity + ",", StringComparison.OrdinalIgnoreCase))
        {
            return cleanCity.Length >= cleanSub.Length ? cleanCity : cleanSub;
        }

        return $"{cleanCity}, {cleanSub}";
    }

    public async Task<LocationCacheEntry> ResolveLocationAsync(CancellationToken cancellationToken = default)
    {
        // 1. Check in-memory cache first (avoids disk I/O completely on recurring 30-min timer)
        if (_memoryCachedLocation != null &&
            !IsPlaceholderCity(_memoryCachedLocation.City) &&
            (DateTime.UtcNow - _memoryCachedLocation.TimestampUtc) < LocationTtl)
        {
            return _memoryCachedLocation;
        }

        // 2. Check disk cache if in-memory cache is cold (7-day TTL)
        var cached = LoadLocationFromCache();
        if (cached != null &&
            !IsPlaceholderCity(cached.City) &&
            (DateTime.UtcNow - cached.TimestampUtc) < LocationTtl)
        {
            if (string.IsNullOrWhiteSpace(cached.Subtitle) && !string.IsNullOrWhiteSpace(cached.Country))
            {
                cached.Subtitle = cached.Country;
            }
            _memoryCachedLocation = cached;
            return cached;
        }

        // 3. Try Windows WinRT Geolocator + reverse geocode (graceful fall-through)
        var winRtLocation = await TryGetWinRtLocationAsync(cancellationToken).ConfigureAwait(false);
        if (winRtLocation != null)
        {
            SaveLocationToCache(winRtLocation);
            return winRtLocation;
        }

        // 4. Try IP Geolocation (ip-api.com with explicit status check)
        var ipLocation = await TryGetIpLocationAsync(cancellationToken).ConfigureAwait(false);
        if (ipLocation != null)
        {
            SaveLocationToCache(ipLocation);
            return ipLocation;
        }

        // 5. Fallback if offline or all fail: return cached if usable, or default
        if (cached != null && !IsPlaceholderCity(cached.City))
        {
            return cached;
        }

        return new LocationCacheEntry
        {
            Latitude = 51.5074,
            Longitude = -0.1278,
            City = "London",
            Country = "United Kingdom",
            Subtitle = "England, United Kingdom",
            TimestampUtc = DateTime.UtcNow
        };
    }

    private async Task<LocationCacheEntry?> TryGetWinRtLocationAsync(CancellationToken cancellationToken)
    {
        try
        {
            var access = await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access != Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed)
            {
                return null;
            }

            var geolocator = new Windows.Devices.Geolocation.Geolocator
            {
                DesiredAccuracyInMeters = 10000
            };

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var geoposition = await geolocator.GetGeopositionAsync(
                maximumAge: TimeSpan.FromMinutes(60),
                timeout: TimeSpan.FromSeconds(3)
            ).AsTask(linkedCts.Token).ConfigureAwait(false);

            if (geoposition?.Coordinate?.Point?.Position is { } pos)
            {
                double lat = Math.Round(pos.Latitude, 4);
                double lon = Math.Round(pos.Longitude, 4);
                return await ReverseGeocodeAsync(lat, lon, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Windows Location services may be disabled, disallowed, or throw on Windows N/LTSC editions.
            // Fall through gracefully.
            Safe.Ignore(ex, "LocationService.TryGetWinRtLocation");
        }

        return null;
    }

    private async Task<LocationCacheEntry?> ReverseGeocodeAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        try
        {
            string latStr = latitude.ToString("F4", CultureInfo.InvariantCulture);
            string lonStr = longitude.ToString("F4", CultureInfo.InvariantCulture);
            string url = $"https://photon.komoot.io/reverse?lat={latStr}&lon={lonStr}&lang=en";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("MetroHub/1.0");

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var body = await JsonSerializer.DeserializeAsync<PhotonResponse>(stream, JsonOptions, timeoutCts.Token).ConfigureAwait(false);
            var props = body?.Features is { Count: > 0 } ? body.Features[0].Properties : null;
            if (props == null) return null;

            string? city = FirstNonBlank(props.City, props.County, props.State, props.Name);
            if (IsPlaceholderCity(city)) return null;

            string subtitle = FormatLocationSubtitle(props.State, props.Country, city);
            return new LocationCacheEntry
            {
                Latitude = latitude,
                Longitude = longitude,
                City = city!,
                Country = props.Country?.Trim() ?? string.Empty,
                Subtitle = subtitle,
                TimestampUtc = DateTime.UtcNow
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.LogThrottled(ex, "LocationService.ReverseGeocode");
            return null;
        }
    }

    private static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        }
        return null;
    }

    private async Task<LocationCacheEntry?> TryGetIpLocationAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(
                "http://ip-api.com/json/?fields=status,message,lat,lon,city,regionName,country",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken
            ).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var ipData = await JsonSerializer.DeserializeAsync<IpApiResponse>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);

            if (ipData == null || !string.Equals(ipData.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (ipData.Lat.HasValue && ipData.Lon.HasValue && !IsPlaceholderCity(ipData.City))
            {
                string city = ipData.City!.Trim();
                string country = ipData.Country?.Trim() ?? string.Empty;
                return new LocationCacheEntry
                {
                    Latitude = Math.Round(ipData.Lat.Value, 4),
                    Longitude = Math.Round(ipData.Lon.Value, 4),
                    City = city,
                    Country = country,
                    Subtitle = FormatLocationSubtitle(ipData.RegionName, country, city),
                    TimestampUtc = DateTime.UtcNow
                };
            }
        }
        catch (Exception ex)
        {
            // Network failure or timeout; fall through gracefully.
            Safe.LogThrottled(ex, "LocationService.TryGetIpLocation");
        }

        return null;
    }

    public async Task<LocationCacheEntry?> SearchCityAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;

        try
        {
            string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(query.Trim())}&count=1&language=en&format=json";
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var geocoding = await JsonSerializer.DeserializeAsync<GeocodingSearchResponse>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);

            if (geocoding?.Results != null && geocoding.Results.Count > 0)
            {
                var first = geocoding.Results[0];
                string country = first.Country?.Trim() ?? string.Empty;
                return new LocationCacheEntry
                {
                    Latitude = Math.Round(first.Latitude, 4),
                    Longitude = Math.Round(first.Longitude, 4),
                    City = first.Name,
                    Country = country,
                    Subtitle = FormatLocationSubtitle(first.Admin1, country, first.Name),
                    TimestampUtc = DateTime.UtcNow
                };
            }
        }
        catch (Exception ex)
        {
            // Geocoding network error
            Safe.LogThrottled(ex, "LocationService.SearchCity");
        }

        return null;
    }

    private static LocationCacheEntry? LoadLocationFromCache()
    {
        try
        {
            if (File.Exists(LocationCachePath))
            {
                string json = File.ReadAllText(LocationCachePath);
                return JsonSerializer.Deserialize<LocationCacheEntry>(json, JsonOptions);
            }
        }
        catch (Exception ex)
        {
            // Cache read error; ignore and re-resolve
            Safe.Ignore(ex, "LocationService.LoadLocationFromCache");
        }

        return null;
    }

    public static void SaveLocationToCache(LocationCacheEntry entry)
    {
        _memoryCachedLocation = entry;
        try
        {
            AppPaths.EnsureDirectory(LocationCachePath);

            string json = JsonSerializer.Serialize(entry, JsonOptions);
            File.WriteAllText(LocationCachePath, json);
        }
        catch (Exception ex)
        {
            // Disk write failure
            Safe.Log(ex, "LocationService.SaveLocationToCache");
        }
    }
}
