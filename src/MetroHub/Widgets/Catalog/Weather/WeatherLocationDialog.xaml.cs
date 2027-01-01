using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core.Models.Geocoding;
using MetroHub.Core.Services;
using MetroHub.Presentation.Dialogs;
using MetroHub.Widgets.Catalog.Weather;
using MetroHub.Widgets.Catalog.Weather.Services;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Direct-pick dialog for searching and setting weather location coordinates.
/// Reuses RadioStationDialog's 48px command bar, zero-shift progress bar, and open empty state.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle manages disposable fields via OnClosed.")]
public sealed partial class WeatherLocationDialog : MetroDialog
{
    private WeatherWidgetViewModel? _weatherVm;
    private CancellationTokenSource? _searchCts;
    private int _searchGeneration;
    private bool _suppressSearch;
    private bool _isSaving;
    private string? _activeKey;

    internal ObservableCollection<GeoResult> Suggestions { get; } = new();

    public WeatherLocationDialog()
    {
        InitializeComponent();
        WeatherSuggestionsList.ItemsSource = Suggestions;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CancelPendingSearch();
                ShowIdleState();
                WeatherLocationService.Instance.ClearCache();
            }
        };
    }

    public void Setup(WeatherWidgetViewModel weatherVm)
    {
        _weatherVm = weatherVm;
        _suppressSearch = true;
        WeatherCityInput.Text = string.Empty;
        ShowIdleState();
        _suppressSearch = false;
        SetBusy(false);
    }

    private void ShowIdleState()
    {
        Suggestions.Clear();
        ResultsHeadingRow.Visibility = Visibility.Collapsed;
        WeatherResultsBorder.Visibility = Visibility.Collapsed;
        WeatherEmptyStatePanel.Visibility = Visibility.Visible;

        bool useCustom = _weatherVm is { IsAutoLocation: false };
        string? city = _weatherVm is { HasCityName: true } ? _weatherVm.CityName : (useCustom ? _weatherVm?.CustomCity : null);
        if (!string.IsNullOrWhiteSpace(city))
        {
            string? subtitle = !string.IsNullOrWhiteSpace(_weatherVm?.LocationSubtitle)
                ? _weatherVm.LocationSubtitle
                : (useCustom ? _weatherVm?.CustomLocationSubtitle : null);

            CurrentLocationCityText.Text = city;
            CurrentLocationSubtitleText.Text = !string.IsNullOrWhiteSpace(subtitle) ? $" · {subtitle}" : string.Empty;
            CurrentLocationRow.Visibility = Visibility.Visible;
            WeatherPlaceholderText.Visibility = Visibility.Collapsed;
        }
        else
        {
            CurrentLocationRow.Visibility = Visibility.Collapsed;
            WeatherPlaceholderText.Text = "No location selected";
            WeatherPlaceholderText.Visibility = Visibility.Visible;
        }
    }

    private void ShowEmptyMessage(string message)
    {
        Suggestions.Clear();
        ResultsHeadingRow.Visibility = Visibility.Collapsed;
        WeatherResultsBorder.Visibility = Visibility.Collapsed;
        CurrentLocationRow.Visibility = Visibility.Collapsed;
        WeatherPlaceholderText.Text = message;
        WeatherPlaceholderText.Visibility = Visibility.Visible;
        WeatherEmptyStatePanel.Visibility = Visibility.Visible;
    }

    private void ShowResultsView()
    {
        WeatherEmptyStatePanel.Visibility = Visibility.Collapsed;
        ResultsHeadingRow.Visibility = Visibility.Visible;
        WeatherResultsBorder.Visibility = Visibility.Visible;
    }

    private async void OnWeatherInputTextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            var raw = WeatherCityInput.Text;
            WeatherStatusMessage.Visibility = Visibility.Collapsed;
            if (_suppressSearch) return;

            string? normalized = WeatherLocationService.NormalizeQuery(raw);
            if (string.IsNullOrEmpty(normalized))
            {
                CancelPendingSearch();
                ShowIdleState();
                return;
            }

            var (location, _) = WeatherLocationService.ParseQuery(normalized);
            if (!WeatherLocationService.LongEnough(location))
            {
                CancelPendingSearch();
                ShowIdleState();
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

            ShowEmptyMessage("Searching locations...");
            WeatherActionSpinner.Visibility = Visibility.Visible;

            try
            {
                await Task.Delay(300, token);
                if (IsDismissing || generation != _searchGeneration || token.IsCancellationRequested) return;

                var results = await WeatherLocationService.Instance.SearchLocationsAsync(normalized, token);
                if (IsDismissing || generation != _searchGeneration || token.IsCancellationRequested) return;

                ApplyResults(results, normalized);
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "WeatherLocationDialog.SearchCanceled");
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.SearchFailed");
                if (IsDismissing) return;
                _activeKey = null;
                ShowEmptyMessage(string.Empty);
                ShowStatus("Couldn't search locations. Check your connection.", isError: true);
            }
            finally
            {
                if (!IsDismissing && generation == _searchGeneration && !_isSaving)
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
            ShowResultsView();
            WeatherSuggestionsList.SelectedIndex = 0;
        }
        else
        {
            string displayQuery = query.Length > 36 ? query[..36] + "..." : query;
            ShowEmptyMessage($"No locations found matching \"{displayQuery}\".");
        }
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        WeatherCityInput.Text = string.Empty;
        WeatherCityInput.Focus();
    }

    private void CancelPendingSearch()
    {
        _activeKey = null;
        _searchGeneration++;
        if (!_isSaving)
        {
            WeatherActionSpinner.Visibility = Visibility.Collapsed;
        }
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
            var target = WeatherSuggestionsList.SelectedItem as GeoResult
                         ?? (Suggestions.Count > 0 ? Suggestions[0] : null);
            SaveLocationAsync(target, WeatherCityInput.Text.Trim())
                .FireAndForget("WeatherLocationDialog.EnterSave");
            e.Handled = true;
        }
    }

    private void OnSuggestionItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsMouseOver: true, DataContext: GeoResult selected })
        {
            e.Handled = true;
            SaveLocationAsync(selected, selected.Name)
                .FireAndForget("WeatherLocationDialog.RowClickSave");
        }
    }

    private void OnSuggestionsListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && WeatherSuggestionsList.SelectedItem is GeoResult selected)
        {
            SaveLocationAsync(selected, selected.Name)
                .FireAndForget("WeatherLocationDialog.ListEnterSave");
            e.Handled = true;
        }
    }

    private void SetBusy(bool isBusy, string? statusText = null)
    {
        _isSaving = isBusy;
        WeatherActionSpinner.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        UseCurrentLocationButton.IsEnabled = !isBusy;
        WeatherCityInput.IsEnabled = !isBusy;
        WeatherSuggestionsList.IsEnabled = !isBusy;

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
            if (_weatherVm == null || _isSaving) return;

            CancelPendingSearch();
            SetBusy(true, "Detecting location...");

            try
            {
                await _weatherVm.UseAutoLocationAsync();
                if (IsDismissing) return;
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "WeatherLocationDialog.UseAutoLocationAsync");
                if (IsDismissing) return;
                SetBusy(false);
                ShowStatus("Couldn't detect location. Try searching by city.", isError: true);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "WeatherLocationDialog.OnWeatherAutoLocationClick");
            if (!IsDismissing) SetBusy(false);
        }
    }

    private async Task SaveLocationAsync(GeoResult? selected, string query)
    {
        if (_weatherVm == null || _isSaving) return;

        bool hasCoords = selected?.Latitude is not null && selected.Longitude is not null;
        if (!hasCoords && string.IsNullOrWhiteSpace(query))
        {
            ShowStatus("Please enter a city or location name.", isError: true);
            WeatherCityInput.Focus();
            return;
        }

        CancelPendingSearch();
        SetBusy(true, hasCoords ? "Saving location..." : "Finding location...");

        try
        {
            bool success = hasCoords
                ? await _weatherVm.SetCustomLocationAsync(selected!.Name, selected.Latitude!.Value, selected.Longitude!.Value, selected.DisplaySubtitle)
                : await _weatherVm.SetCustomCityAsync(query);

            if (IsDismissing) return;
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
            Safe.Log(ex, "WeatherLocationDialog.SaveLocationAsync");
            if (IsDismissing) return;
            SetBusy(false);
            ShowStatus("Couldn't set location. Try again.", isError: true);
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

internal sealed class GeoCoordinatesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not GeoResult { Latitude: { } lat, Longitude: { } lon })
            return string.Empty;

        string ns = lat >= 0 ? "N" : "S";
        string ew = lon >= 0 ? "E" : "W";
        return string.Format(CultureInfo.InvariantCulture, "{0:0.00}° {1}, {2:0.00}° {3}", Math.Abs(lat), ns, Math.Abs(lon), ew);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
