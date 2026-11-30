using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core;
using MetroHub.Core.Models.Geocoding;
using MetroHub.Core.Services;
using MetroHub.Presentation.Dialogs;
using MetroHub.Widgets.Catalog.Weather;
using MetroHub.Widgets.Catalog.Weather.Services;
using Wpf.Ui.Controls;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Dedicated dialog for searching, previewing, and setting weather location coordinates.
/// Inherits from MetroDialog for automatic acrylic backdrop, window dragging, and styling.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle manages disposable fields via OnClosed.")]
public sealed partial class WeatherLocationDialog : MetroDialog
{
    private WeatherWidgetViewModel? _weatherVm;
    private CancellationTokenSource? _searchCts;
    private int _searchGeneration;
    private bool _suppressSearch;
    private string? _activeKey;
    private GeoResult? _selectedLocation;
    private string? _selectedDisplay;

    internal ObservableCollection<GeoResult> Suggestions { get; } = new();

    public WeatherLocationDialog()
    {
        InitializeComponent();
        WeatherSuggestionsList.ItemsSource = Suggestions;
        IsVisibleChanged += (s, e) =>
        {
            if (!IsVisible)
            {
                CancelPendingSearch();
                HideSuggestions();
                WeatherLocationService.Instance.ClearCache();
            }
        };
    }

    public void Setup(WeatherWidgetViewModel weatherVm)
    {
        _weatherVm = weatherVm;
        _suppressSearch = true;
        _selectedLocation = null;
        _selectedDisplay = null;

        string initialCity = string.Empty;
        if (weatherVm != null && !weatherVm.IsAutoLocation)
        {
            string candidate = !string.IsNullOrWhiteSpace(weatherVm.CustomCity)
                ? weatherVm.CustomCity
                : weatherVm.CityName;
            if (!string.Equals(candidate, "My Location", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(candidate, "Locating...", StringComparison.OrdinalIgnoreCase))
            {
                initialCity = candidate;
            }
        }

        WeatherCityInput.Text = initialCity;
        WeatherCityInput.CaretIndex = initialCity.Length;
        _suppressSearch = false;

        SetBusy(false);
    }

    private async void OnWeatherInputTextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            WeatherStatusMessage.Visibility = Visibility.Collapsed;
            if (_suppressSearch) return;

            _selectedLocation = null;
            _selectedDisplay = null;

            var raw = WeatherCityInput.Text;
            string? normalized = WeatherLocationService.NormalizeQuery(raw);

            if (string.IsNullOrEmpty(normalized))
            {
                CancelPendingSearch();
                HideSuggestions();
                _selectedLocation = null;
                return;
            }

            var (location, _) = WeatherLocationService.ParseQuery(normalized);
            if (!WeatherLocationService.LongEnough(location))
            {
                CancelPendingSearch();
                HideSuggestions();
                _selectedLocation = null;
                return;
            }

            if (string.Equals(normalized, _activeKey, StringComparison.Ordinal))
            {
                return;
            }

            CancelPendingSearch();
            _selectedLocation = null;

            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;
            int generation = ++_searchGeneration;
            _activeKey = normalized;

            try
            {
                await Task.Delay(300, token);
                if (generation != _searchGeneration || token.IsCancellationRequested) return;

                var results = await WeatherLocationService.Instance.SearchLocationsAsync(normalized, token);
                if (generation != _searchGeneration || token.IsCancellationRequested) return;

                ShowSuggestions(results);
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "WeatherLocationDialog.SearchCanceled");
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.SearchFailed");
                ShowStatus($"Location search failed: {ex.Message}", isError: true);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherLocationDialog.OnWeatherInputTextChanged");
        }
    }

    private void ShowSuggestions(IReadOnlyList<GeoResult> results)
    {
        Suggestions.Clear();
        foreach (var r in results)
        {
            Suggestions.Add(r);
        }

        if (Suggestions.Count > 0)
        {
            WeatherSuggestionsPopup.IsOpen = true;
            WeatherSuggestionsList.SelectedIndex = 0;
        }
        else
        {
            HideSuggestions();
        }
    }

    private void HideSuggestions()
    {
        WeatherSuggestionsPopup.IsOpen = false;
        Suggestions.Clear();
    }

    private void CancelPendingSearch()
    {
        _activeKey = null;
        _searchGeneration++;
        var cts = _searchCts;
        _searchCts = null;
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "WeatherLocationDialog.CancelPendingSearch");
        }
    }

    private void OnWeatherInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && WeatherSuggestionsPopup.IsOpen)
        {
            WeatherSuggestionsList.Focus();
            if (WeatherSuggestionsList.SelectedIndex < 0)
            {
                WeatherSuggestionsList.SelectedIndex = 0;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (WeatherSuggestionsPopup.IsOpen && WeatherSuggestionsList.SelectedItem is GeoResult selected)
            {
                SelectSuggestion(selected);
                e.Handled = true;
            }
            else
            {
                OnSaveLocationClick(sender, e);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (WeatherSuggestionsPopup.IsOpen)
            {
                HideSuggestions();
                e.Handled = true;
            }
            else
            {
                DialogResult = false;
                Close();
            }
        }
    }

    private void OnSuggestionsListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && WeatherSuggestionsList.SelectedItem is GeoResult selected)
        {
            SelectSuggestion(selected);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideSuggestions();
            WeatherCityInput.Focus();
            e.Handled = true;
        }
    }

    private void OnSuggestionListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (WeatherSuggestionsList.SelectedItem is GeoResult selected)
        {
            SelectSuggestion(selected);
        }
    }

    private void SelectSuggestion(GeoResult selected)
    {
        _suppressSearch = true;
        _selectedLocation = selected;

        string display = !string.IsNullOrWhiteSpace(selected.DisplaySubtitle)
            ? $"{selected.Name}, {selected.DisplaySubtitle}"
            : selected.Name;
        _selectedDisplay = display;

        WeatherCityInput.Text = display;
        WeatherCityInput.CaretIndex = display.Length;
        HideSuggestions();
        _suppressSearch = false;
    }

    private void SetBusy(bool isBusy, string? statusText = null)
    {
        WeatherActionSpinner.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        UseCurrentLocationButton.IsEnabled = !isBusy;
        SaveLocationButton.IsEnabled = !isBusy;

        if (!string.IsNullOrWhiteSpace(statusText))
        {
            ShowStatus(statusText, isError: false);
        }
        else
        {
            WeatherStatusMessage.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        WeatherStatusMessage.Text = message;
        string brushKey = isError ? "StatusErrorBrush" : "TextSecondaryBrush";
        if (TryFindResource(brushKey) is Brush brush)
        {
            WeatherStatusMessage.Foreground = brush;
        }
        WeatherStatusMessage.Visibility = Visibility.Visible;
    }

    private async void OnWeatherAutoLocationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_weatherVm == null || !UseCurrentLocationButton.IsEnabled) return;

            HideSuggestions();
            CancelPendingSearch();
            SetBusy(true, "Detecting location...");

            try
            {
                await _weatherVm.UseAutoLocationAsync();
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.UseAutoLocationAsync");
                SetBusy(false);
                ShowStatus($"Error: {ex.Message}", isError: true);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherLocationDialog.OnWeatherAutoLocationClick");
            SetBusy(false);
        }
    }

    private async void OnSaveLocationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_weatherVm == null || !SaveLocationButton.IsEnabled) return;
            string query = WeatherCityInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(query))
            {
                ShowStatus("Please enter a city or location name.", isError: true);
                WeatherCityInput.Focus();
                return;
            }

            HideSuggestions();
            CancelPendingSearch();
            SetBusy(true, "Finding location...");

            try
            {
                bool matchesSelected = _selectedLocation != null &&
                    _selectedLocation.Latitude.HasValue &&
                    _selectedLocation.Longitude.HasValue &&
                    (string.Equals(_selectedLocation.Name.Trim(), query, StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrEmpty(_selectedDisplay) &&
                      string.Equals(_selectedDisplay, query, StringComparison.OrdinalIgnoreCase)));

                bool success = matchesSelected
                    ? await _weatherVm.SetCustomLocationAsync(_selectedLocation!.Name, _selectedLocation.Latitude!.Value, _selectedLocation.Longitude!.Value)
                    : await _weatherVm.SetCustomCityAsync(query);

                if (success)
                {
                    DialogResult = true;
                    Close();
                }
                else
                {
                    SetBusy(false);
                    ShowStatus($"City \"{query}\" not found. Try including region/country.", isError: true);
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.SetCustomLocationAsync");
                SetBusy(false);
                ShowStatus($"Search failed: {ex.Message}", isError: true);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherLocationDialog.OnSaveLocationClick");
            SetBusy(false);
        }
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    public static bool Show(Window? owner, WeatherWidgetViewModel weatherVm)
    {
        var dlg = new WeatherLocationDialog
        {
            Owner = owner
        };
        dlg.Setup(weatherVm);
        return dlg.ShowDialog() == true;
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelPendingSearch();
        base.OnClosed(e);
    }
}
