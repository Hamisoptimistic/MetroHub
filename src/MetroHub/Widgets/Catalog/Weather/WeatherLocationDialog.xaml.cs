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

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Dedicated dialog for searching and setting weather location coordinates.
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

    internal ObservableCollection<GeoResult> Suggestions { get; } = new();

    public WeatherLocationDialog()
    {
        InitializeComponent();
        WeatherSuggestionsList.ItemsSource = Suggestions;
        WeatherPlaceholderText.Text = GetIdlePlaceholderText();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CancelPendingSearch();
                ResetResults(GetIdlePlaceholderText());
                WeatherLocationService.Instance.ClearCache();
            }
        };
    }

    public void Setup(WeatherWidgetViewModel weatherVm)
    {
        _weatherVm = weatherVm;
        _suppressSearch = true;
        _selectedLocation = null;

        WeatherCityInput.Text = string.Empty;
        WeatherSearchWatermark.Visibility = Visibility.Visible;
        ResetResults(GetIdlePlaceholderText());
        _suppressSearch = false;

        SetBusy(false);
    }

    private string GetIdlePlaceholderText()
    {
        string? active = _weatherVm?.FullLocationDisplay;
        return !string.IsNullOrWhiteSpace(active)
            ? $"Current Location: {active}"
            : "No location selected";
    }

    private void UpdateSaveButtonState()
    {
        SaveLocationButton.IsEnabled = !string.IsNullOrWhiteSpace(WeatherCityInput.Text) || _selectedLocation != null;
    }

    private async void OnWeatherInputTextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            var raw = WeatherCityInput.Text;
            WeatherSearchWatermark.Visibility = string.IsNullOrEmpty(raw) ? Visibility.Visible : Visibility.Collapsed;
            WeatherStatusMessage.Visibility = Visibility.Collapsed;
            if (_suppressSearch) return;

            _selectedLocation = null;
            UpdateSaveButtonState();

            string? normalized = WeatherLocationService.NormalizeQuery(raw);
            if (string.IsNullOrEmpty(normalized))
            {
                CancelPendingSearch();
                ResetResults(GetIdlePlaceholderText());
                return;
            }

            var (location, _) = WeatherLocationService.ParseQuery(normalized);
            if (!WeatherLocationService.LongEnough(location))
            {
                CancelPendingSearch();
                ResetResults(GetIdlePlaceholderText());
                return;
            }

            if (string.Equals(normalized, _activeKey, StringComparison.Ordinal))
            {
                return;
            }

            CancelPendingSearch();
            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;
            int generation = ++_searchGeneration;
            _activeKey = normalized;

            WeatherPlaceholderText.Visibility = Visibility.Collapsed;
            WeatherActionSpinner.Visibility = Visibility.Visible;

            try
            {
                await Task.Delay(300, token);
                if (generation != _searchGeneration || token.IsCancellationRequested) return;

                var results = await WeatherLocationService.Instance.SearchLocationsAsync(normalized, token);
                if (generation != _searchGeneration || token.IsCancellationRequested) return;

                ApplyResults(results, normalized);
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "WeatherLocationDialog.SearchCanceled");
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.SearchFailed");
                ResetResults(GetIdlePlaceholderText());
                ShowStatus($"Location search failed: {ex.Message}", isError: true);
            }
            finally
            {
                if (generation == _searchGeneration)
                {
                    WeatherActionSpinner.Visibility = Visibility.Collapsed;
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherLocationDialog.OnWeatherInputTextChanged");
        }
    }

    private void ApplyResults(IReadOnlyList<GeoResult> results, string query)
    {
        Suggestions.Clear();
        foreach (var r in results)
        {
            Suggestions.Add(r);
        }

        if (Suggestions.Count > 0)
        {
            WeatherPlaceholderText.Visibility = Visibility.Collapsed;
            WeatherSuggestionsList.SelectedIndex = 0;
        }
        else
        {
            string displayQuery = query.Length > 36 ? query[..36] + "..." : query;
            ResetResults($"No locations found matching \"{displayQuery}\".");
        }
    }

    private void ResetResults(string placeholder)
    {
        Suggestions.Clear();
        _selectedLocation = null;
        WeatherPlaceholderText.Text = placeholder;
        WeatherPlaceholderText.Visibility = Visibility.Visible;
    }

    private void CancelPendingSearch()
    {
        _activeKey = null;
        _searchGeneration++;
        WeatherActionSpinner.Visibility = Visibility.Collapsed;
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
        if (e.Key == Key.Down && Suggestions.Count > 0)
        {
            WeatherSuggestionsList.SelectedIndex = WeatherSuggestionsList.SelectedIndex < Suggestions.Count - 1
                ? WeatherSuggestionsList.SelectedIndex + 1
                : 0;
            WeatherSuggestionsList.ScrollIntoView(WeatherSuggestionsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && Suggestions.Count > 0)
        {
            WeatherSuggestionsList.SelectedIndex = WeatherSuggestionsList.SelectedIndex > 0
                ? WeatherSuggestionsList.SelectedIndex - 1
                : Suggestions.Count - 1;
            WeatherSuggestionsList.ScrollIntoView(WeatherSuggestionsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            OnSaveLocationClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnSuggestionsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedLocation = WeatherSuggestionsList.SelectedItem as GeoResult;
        UpdateSaveButtonState();
    }

    private void OnSuggestionListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WeatherSuggestionsList.SelectedItem is GeoResult)
        {
            OnSaveLocationClick(sender, e);
        }
    }

    private void OnSuggestionsListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && WeatherSuggestionsList.SelectedItem is GeoResult)
        {
            OnSaveLocationClick(sender, e);
            e.Handled = true;
        }
    }

    private void SetBusy(bool isBusy, string? statusText = null)
    {
        WeatherActionSpinner.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        UseCurrentLocationButton.IsEnabled = !isBusy;
        WeatherCityInput.IsEnabled = !isBusy;
        WeatherSuggestionsList.IsEnabled = !isBusy;
        if (isBusy)
        {
            SaveLocationButton.IsEnabled = false;
        }
        else
        {
            UpdateSaveButtonState();
        }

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
            GeoResult? selected = _selectedLocation;
            bool hasSelectedCoords = selected?.Latitude is not null && selected.Longitude is not null;

            if (!hasSelectedCoords && string.IsNullOrWhiteSpace(query))
            {
                ShowStatus("Please enter a city or location name.", isError: true);
                WeatherCityInput.Focus();
                return;
            }

            CancelPendingSearch();
            SetBusy(true, "Finding location...");

            try
            {
                bool success = hasSelectedCoords
                    ? await _weatherVm.SetCustomLocationAsync(selected!.Name, selected.Latitude!.Value, selected.Longitude!.Value, selected.DisplaySubtitle)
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
