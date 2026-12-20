using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MetroHub.Core.Services;
using MetroHub.Presentation.Dialogs;
using MetroHub.Presentation.Themes;
using MetroHub.Widgets.Catalog.Radio;
using MetroHub.Widgets.Catalog.Radio.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Modal dialog for searching online radio stations, adding direct stream URLs,
/// and managing station categories using a unified command bar and pinned preview card.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle manages disposable fields via OnDialogClosed.")]
public sealed partial class RadioStationDialog : MetroDialog
{
    private readonly RadioStreamPreviewController _previewController = new();
    private RadioStation? _radioStationResult;
    private CancellationTokenSource? _radioSearchCts;
    private CancellationTokenSource? _radioProbeCts;
    private DispatcherTimer? _previewErrorFadeTimer;
    private long _previewBannerGeneration;
    private string? _initialRadioCategoryId;
    private RadioSearchResultItem? _selectedRadioSearchResult;
    private StreamProbeResult? _lastProbeResult;
    private bool _isDirectUrlSelection;
    private bool _isCategoriesMode;

    internal ObservableCollection<RadioSearchResultItem> RadioSearchResults { get; } = new();
    internal ObservableCollection<RadioCategory> RadioCategories { get; } = new();
    public RadioCategoryManagementViewModel CategoryViewModel { get; } = new();

    public RadioStation? RadioStationResult => _radioStationResult;

    public RadioStationDialog()
    {
        InitializeComponent();
        Background = Brushes.Transparent;
        RadioSearchResultsList.ItemsSource = RadioSearchResults;
        RadioCategoryComboBox.ItemsSource = RadioCategories;
        RadioCategoriesPanel.DataContext = CategoryViewModel;
        RadioCatalogService.Instance.CatalogChanged += OnCatalogChanged;
        Loaded += OnDialogLoaded;
        Closed += OnDialogClosed;
        IsVisibleChanged += OnWindowIsVisibleChanged;
        PreviewKeyDown += OnDialogPreviewKeyDown;
        PreviewMouseDown += OnDialogPreviewMouseDown;
        RowIconPickerPopup.Closed += (_, _) => RowIconPickerPopup.Tag = null;

        _previewController.PreviewError += OnPreviewError;
    }

    public static RadioStation? Show(Window? owner, string activeCategoryId = "ambient")
    {
        var window = new RadioStationDialog
        {
            Owner = owner
        };
        window.Setup(activeCategoryId);
        return window.ShowDialog() == true ? window.RadioStationResult : null;
    }

    public void Setup(string activeCategoryId = "ambient")
    {
        _initialRadioCategoryId = string.IsNullOrWhiteSpace(activeCategoryId) ? "ambient" : activeCategoryId.ToLowerInvariant();
        _radioStationResult = null;
        _lastProbeResult = null;
        _isDirectUrlSelection = false;
        _isCategoriesMode = false;

        Title = "Add Radio Station";
        PrimaryActionButton.Content = "Add Station";
        PrimaryActionButton.IsEnabled = false;
        PrimaryActionButton.IsDefault = true;

        LoadCategories();
        CategoryViewModel.RefreshCategories();

        SetCategoriesMode(false);
        RadioSearchInput.Text = string.Empty;
        CommandBarIcon.Symbol = SymbolRegular.Search24;
        CommandProgressBar.Visibility = Visibility.Collapsed;
        RadioSearchResults.Clear();
        ClearPreviewCard(restoreSearchFocus: false);
        ShowEmptyState("Search stations or paste a stream URL");
        ClearPreviewStatus();
    }

    private void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        LoadLinkFaviconAsync("https://fmstream.org/index.php", FMStreamFaviconImage, FMStreamFallbackIcon)
            .FireAndForget("RadioStationDialog.LoadFMStreamFavicon");
        LoadLinkFaviconAsync("https://streamurl.link/genre/", StreamUrlFaviconImage, StreamUrlFallbackIcon)
            .FireAndForget("RadioStationDialog.LoadStreamUrlFavicon");
        RadioSearchInput.Focus();
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        DetachSelectedItem();
        if (_previewErrorFadeTimer != null)
        {
            _previewErrorFadeTimer.Stop();
            _previewErrorFadeTimer.Tick -= OnPreviewErrorFadeTimerTick;
            _previewErrorFadeTimer = null;
        }
        ClearPreviewStatus();
        _previewController.PreviewError -= OnPreviewError;
        _previewController.Dispose();
        Loaded -= OnDialogLoaded;
        RadioCatalogService.Instance.CatalogChanged -= OnCatalogChanged;
        CancelPendingSearch();
        CancelPendingProbe();
        CategoryViewModel.Dispose();
    }

    private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            _previewErrorFadeTimer?.Stop();
            _previewController.Stop();
            CancelPendingSearch();
            CancelPendingProbe();
        }
    }

    private void OnCatalogChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(SyncCategoryComboBox).FireAndForget("RadioStationDialog.OnCatalogChanged");
    }

    private void LoadCategories()
    {
        RadioCategories.Clear();
        var catalog = RadioCatalogService.Instance.GetCatalog();
        if (catalog?.Categories != null)
        {
            foreach (var cat in catalog.Categories)
            {
                RadioCategories.Add(cat);
            }
        }

        var match = RadioCategories.FirstOrDefault(c => string.Equals(c.Id, _initialRadioCategoryId, StringComparison.OrdinalIgnoreCase))
                    ?? RadioCategories.FirstOrDefault();
        if (match != null)
        {
            RadioCategoryComboBox.SelectedItem = match;
        }
    }

    private void SyncCategoryComboBox()
    {
        string currentSelectedId = GetSelectedCategoryId();
        LoadCategories();
        var match = RadioCategories.FirstOrDefault(c => string.Equals(c.Id, currentSelectedId, StringComparison.OrdinalIgnoreCase))
                    ?? RadioCategories.FirstOrDefault();
        if (match != null)
        {
            RadioCategoryComboBox.SelectedItem = match;
        }
    }

    #region Mode Switching & Keyboard Navigation

    private void OnOpenCategoriesClick(object sender, RoutedEventArgs e) => SetCategoriesMode(true);

    private void OnCloseCategoriesClick(object sender, RoutedEventArgs e) => SetCategoriesMode(false);

    private void SetCategoriesMode(bool openCategories)
    {
        _isCategoriesMode = openCategories;
        _previewController.Stop();
        ClearPreviewStatus();

        if (openCategories)
        {
            Title = "Manage Categories";
            PrimaryActionButton.IsDefault = false;
            DiscoverHeaderRow.Visibility = Visibility.Collapsed;
            CategoriesHeaderRow.Visibility = Visibility.Visible;
            RadioSearchPanel.Visibility = Visibility.Collapsed;
            RadioSearchSelectionPanel.Visibility = Visibility.Collapsed;
            RadioCategoriesPanel.Visibility = Visibility.Visible;
            CommandProgressBar.Visibility = Visibility.Collapsed;

            CategoryViewModel.RefreshCategories();
            NewCategoryNameTextBox.Focus();
        }
        else
        {
            Title = "Add Radio Station";
            PrimaryActionButton.IsDefault = true;
            CategoriesHeaderRow.Visibility = Visibility.Collapsed;
            DiscoverHeaderRow.Visibility = Visibility.Visible;
            RadioCategoriesPanel.Visibility = Visibility.Collapsed;
            RadioSearchPanel.Visibility = Visibility.Visible;
            RadioSearchSelectionPanel.Visibility = _selectedRadioSearchResult != null ? Visibility.Visible : Visibility.Collapsed;

            SyncCategoryComboBox();
            UpdateAddButtonState();
            UpdateResultsHeading();
            RadioSearchInput.Focus();
        }
    }

    private void OnDialogPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        var renamingItem = CategoryViewModel.Categories.FirstOrDefault(c => c.IsRenaming);
        if (renamingItem != null)
        {
            CategoryViewModel.CancelRenameCommand.Execute(renamingItem);
            e.Handled = true;
            return;
        }

        var pendingDeleteItem = CategoryViewModel.Categories.FirstOrDefault(c => c.IsPendingDelete);
        if (pendingDeleteItem != null)
        {
            CategoryViewModel.CancelDeleteCommand.Execute(pendingDeleteItem);
            e.Handled = true;
            return;
        }

        if (_isCategoriesMode)
        {
            SetCategoriesMode(false);
            e.Handled = true;
            return;
        }

        if (RadioSearchSelectionPanel.Visibility == Visibility.Visible)
        {
            ClearPreviewCard(restoreSearchFocus: true);
            e.Handled = true;
        }
    }

    #endregion

    #region Unified Command Bar (Search + Direct URL Auto-Detect)

    private static bool IsDirectStreamUrl(string text)
        => text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private void OnRadioSearchInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && RadioSearchResults.Count > 0)
        {
            RadioSearchResultsList.SelectedIndex = RadioSearchResultsList.SelectedIndex < RadioSearchResults.Count - 1
                ? RadioSearchResultsList.SelectedIndex + 1
                : 0;
            RadioSearchResultsList.ScrollIntoView(RadioSearchResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && RadioSearchResults.Count > 0)
        {
            RadioSearchResultsList.SelectedIndex = RadioSearchResultsList.SelectedIndex > 0
                ? RadioSearchResultsList.SelectedIndex - 1
                : RadioSearchResults.Count - 1;
            RadioSearchResultsList.ScrollIntoView(RadioSearchResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (RadioSearchResultsList.SelectedItem is RadioSearchResultItem selected)
            {
                SelectRadioSearchResult(selected);
                e.Handled = true;
            }
            else if (!_isDirectUrlSelection && RadioSearchResults.Count > 0)
            {
                RadioSearchResultsList.SelectedIndex = 0;
                SelectRadioSearchResult(RadioSearchResults[0]);
                e.Handled = true;
            }
        }
    }

    private void OnRadioSearchInputTextChanged(object sender, TextChangedEventArgs e)
    {
        _previewController.Stop();
        ClearPreviewStatus();
        CancelPendingSearch();
        CancelPendingProbe();

        string trimmed = RadioSearchInput.Text.Trim();
        if (IsDirectStreamUrl(trimmed))
        {
            CommandBarIcon.Symbol = SymbolRegular.Link24;
            RadioSearchResults.Clear();
            HideResultsView();
            StartUrlProbe(trimmed);
            return;
        }

        CommandBarIcon.Symbol = SymbolRegular.Search24;
        if (_isDirectUrlSelection)
        {
            _lastProbeResult = null;
            ClearPreviewCard(restoreSearchFocus: false);
        }

        if (trimmed.Length < 2)
        {
            CommandProgressBar.Visibility = Visibility.Collapsed;
            RadioSearchResults.Clear();
            ShowEmptyState("Search stations or paste a stream URL");
            if (_selectedRadioSearchResult != null && !_isDirectUrlSelection)
            {
                ClearPreviewCard(restoreSearchFocus: false);
            }
            return;
        }

        StartStationSearch(trimmed);
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        RadioSearchInput.Text = string.Empty;
        ClearPreviewCard(restoreSearchFocus: true);
    }

    private void StartStationSearch(string query)
    {
        _radioSearchCts = new CancellationTokenSource();
        var token = _radioSearchCts.Token;

        RadioEmptyStatePanel.Visibility = Visibility.Collapsed;
        CommandProgressBar.Visibility = Visibility.Visible;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token);
                if (token.IsCancellationRequested) return;

                var results = await RadioBrowserClient.Instance.SearchStationsAsync(query, limit: 50, ct: token);
                if (token.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    CommandProgressBar.Visibility = Visibility.Collapsed;
                    RadioSearchResults.Clear();

                    if (results.Count == 0)
                    {
                        string displayQuery = query.Length > 36 ? query[..36] + "..." : query;
                        ShowEmptyState($"No stations found matching \"{displayQuery}\".");
                        return;
                    }

                    foreach (var s in results)
                    {
                        var parts = new List<string>(2);
                        if (!string.IsNullOrWhiteSpace(s.CountryCode)) parts.Add(s.CountryCode.Trim());
                        if (!string.IsNullOrWhiteSpace(s.Tags))
                        {
                            string topTags = string.Join(", ", s.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3));
                            if (!string.IsNullOrWhiteSpace(topTags)) parts.Add(topTags);
                        }

                        string subtitle = parts.Count > 0 ? string.Join(" / ", parts) : "Online Radio";
                        string bitrate = s.Bitrate > 0 ? $"{s.Bitrate} kbps" : (!string.IsNullOrWhiteSpace(s.Codec) ? s.Codec.ToUpperInvariant() : "Stream");

                        RadioSearchResults.Add(new RadioSearchResultItem
                        {
                            Name = s.Name.Trim(),
                            Subtitle = subtitle,
                            BitrateDisplay = bitrate,
                            ResolvedStreamUrl = !string.IsNullOrWhiteSpace(s.UrlResolved) ? s.UrlResolved : s.Url,
                            StationUuid = !string.IsNullOrWhiteSpace(s.StationUuid) ? s.StationUuid : null,
                            BitrateKbps = s.Bitrate > 0 ? s.Bitrate : 128,
                            Codec = !string.IsNullOrWhiteSpace(s.Codec) ? s.Codec.ToUpperInvariant() : null,
                            CountryCode = !string.IsNullOrWhiteSpace(s.CountryCode) ? s.CountryCode.Trim().ToUpperInvariant() : null,
                            Tags = parts.Count > 1 ? parts[1] : (!string.IsNullOrWhiteSpace(s.Tags) ? s.Tags.Trim() : null)
                        });
                    }

                    ShowResultsView();
                });
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "RadioStationDialog.SearchStationsCancelled");
            }
            catch (Exception ex)
            {
                Safe.Log("RadioStationDialog.SearchStations", ex);
                if (!token.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        CommandProgressBar.Visibility = Visibility.Collapsed;
                        _previewBannerGeneration++;
                        _previewErrorFadeTimer?.Stop();
                        ShowStatusLabel(RadioSearchStatusMessage, "Search failed. Check your connection and try again.");
                        if (RadioSearchResults.Count == 0)
                        {
                            ShowEmptyState("Search stations or paste a stream URL");
                        }
                    });
                }
            }
        }, token).FireAndForget("RadioStationDialog.SearchStations");
    }

    private void StartUrlProbe(string rawUrl)
    {
        _lastProbeResult = null;
        _radioProbeCts = new CancellationTokenSource();
        var token = _radioProbeCts.Token;

        CommandProgressBar.Visibility = Visibility.Visible;
        ShowEmptyState("Checking stream link...");

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token);
                if (token.IsCancellationRequested) return;

                var result = await StreamUrlProbeService.Instance.ProbeUrlAsync(rawUrl, token);
                if (token.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    CommandProgressBar.Visibility = Visibility.Collapsed;
                    _lastProbeResult = result;

                    if (result.IsValid)
                    {
                        string inferredName = !string.IsNullOrWhiteSpace(result.InferredName)
                            ? result.InferredName
                            : InferHostName(rawUrl);

                        var directItem = new RadioSearchResultItem
                        {
                            Name = inferredName,
                            Subtitle = "Direct Stream",
                            BitrateDisplay = result.BitrateKbps > 0 ? $"{result.BitrateKbps} kbps" : "Stream",
                            ResolvedStreamUrl = result.ResolvedStreamUrl ?? rawUrl,
                            StationUuid = null,
                            BitrateKbps = result.BitrateKbps > 0 ? result.BitrateKbps : 128,
                            Codec = InferCodecFromContentType(result.ContentType),
                            CountryCode = "Direct"
                        };

                        ShowEmptyState("Search stations or paste a stream URL");
                        ShowPreviewCard(directItem, isDirectUrl: true, focusNameInput: false);
                    }
                    else
                    {
                        ClearPreviewCard(restoreSearchFocus: false);
                        ShowEmptyState("Search stations or paste a stream URL");
                        ShowStatusLabel(RadioSearchStatusMessage, result.ErrorMessage ?? "Invalid stream link.");
                    }
                });
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "RadioStationDialog.ProbeUrlCancelled");
            }
            catch (Exception ex)
            {
                Safe.Log("RadioStationDialog.ProbeUrl", ex);
                if (!token.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        CommandProgressBar.Visibility = Visibility.Collapsed;
                        ClearPreviewCard(restoreSearchFocus: false);
                        ShowEmptyState("Search stations or paste a stream URL");
                        ShowStatusLabel(RadioSearchStatusMessage, "Couldn't check this link. Verify it and try again.");
                    });
                }
            }
        }, token).FireAndForget("RadioStationDialog.ProbeUrl");
    }

    private static string InferHostName(string rawUrl)
    {
        try
        {
            string host = new Uri(rawUrl).Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
            int dot = host.IndexOf('.');
            return dot > 0 ? char.ToUpperInvariant(host[0]) + host[1..dot] : host;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "RadioStationDialog.InferHostName");
            return "Radio Stream";
        }
    }

    private void ShowResultsView()
    {
        RadioEmptyStatePanel.Visibility = Visibility.Collapsed;
        ResultsHeadingRow.Visibility = Visibility.Visible;
        RadioSearchResultsBorder.Visibility = Visibility.Visible;
        UpdateResultsHeading();
    }

    private void HideResultsView()
    {
        ResultsHeadingRow.Visibility = Visibility.Collapsed;
        RadioSearchResultsBorder.Visibility = Visibility.Collapsed;
    }

    private void ShowEmptyState(string message)
    {
        HideResultsView();
        RadioSearchPlaceholderText.Text = message;
        RadioEmptyStatePanel.Visibility = Visibility.Visible;
    }

    private void UpdateResultsHeading()
    {
        ResultsHeadingText.Text = RadioSearchSelectionPanel.Visibility == Visibility.Visible
            ? "Other Results"
            : "Results";
    }

    #endregion

    #region Unified Pinned Preview Card & Playback

    private void OnRadioSearchResultsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RadioSearchResultsList.SelectedItem is RadioSearchResultItem item)
        {
            SelectRadioSearchResult(item);
        }
    }

    private void OnSearchResultPlayPauseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ClearPreviewStatus();
        if (sender is FrameworkElement { DataContext: RadioSearchResultItem item })
        {
            _previewController.TogglePlayPause(item);
        }
    }

    private void OnSelectedStationCardPlayPauseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ClearPreviewStatus();
        if (_selectedRadioSearchResult != null)
        {
            _previewController.TogglePlayPause(_selectedRadioSearchResult);
            UpdatePreviewCardPlaybackState();
        }
    }

    private void UpdatePreviewCardPlaybackState()
    {
        if (RadioSelectedStationPlayIcon == null || RadioSelectedStationBufferingRing == null || RadioSelectedStationPauseIcon == null)
            return;

        if (_selectedRadioSearchResult is { IsBuffering: true })
        {
            RadioSelectedStationPlayIcon.Visibility = Visibility.Collapsed;
            RadioSelectedStationPauseIcon.Visibility = Visibility.Collapsed;
            RadioSelectedStationBufferingRing.Visibility = Visibility.Visible;
        }
        else if (_selectedRadioSearchResult is { IsPlaying: true })
        {
            RadioSelectedStationPlayIcon.Visibility = Visibility.Collapsed;
            RadioSelectedStationPauseIcon.Visibility = Visibility.Visible;
            RadioSelectedStationBufferingRing.Visibility = Visibility.Collapsed;
        }
        else
        {
            RadioSelectedStationPlayIcon.Visibility = Visibility.Visible;
            RadioSelectedStationPauseIcon.Visibility = Visibility.Collapsed;
            RadioSelectedStationBufferingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSelectedSearchResultPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RadioSearchResultItem.IsPlaying) or nameof(RadioSearchResultItem.IsBuffering))
        {
            Dispatcher.InvokeAsync(UpdatePreviewCardPlaybackState).FireAndForget("RadioStationDialog.UpdatePreviewCardPlaybackState");
        }
    }

    private void DetachSelectedItem()
    {
        if (_selectedRadioSearchResult != null)
        {
            _selectedRadioSearchResult.PropertyChanged -= OnSelectedSearchResultPropertyChanged;
            _selectedRadioSearchResult = null;
        }
    }

    internal void SelectRadioSearchResult(RadioSearchResultItem item)
        => ShowPreviewCard(item, isDirectUrl: false, focusNameInput: true);

    private void ShowPreviewCard(RadioSearchResultItem item, bool isDirectUrl, bool focusNameInput)
    {
        DetachSelectedItem();
        _isDirectUrlSelection = isDirectUrl;
        _selectedRadioSearchResult = item;
        _selectedRadioSearchResult.PropertyChanged += OnSelectedSearchResultPropertyChanged;
        UpdatePreviewCardPlaybackState();

        RadioSearchSelectionPanel.Visibility = Visibility.Visible;
        RadioSelectedStationOriginalName.Text = item.Name;
        RadioSelectedStationStreamUrl.Text = item.ResolvedStreamUrl;
        RadioSelectedStationStreamUrl.ToolTip = item.ResolvedStreamUrl;

        RadioSelectedStationCountryText.Text = !string.IsNullOrWhiteSpace(item.CountryCode)
            ? (item.CountryCode.Length <= 3 ? item.CountryCode.ToUpperInvariant() : item.CountryCode)
            : "Global";

        bool hasKbps = item.BitrateDisplay.Contains("kbps", StringComparison.OrdinalIgnoreCase);
        bool hasCodec = !string.IsNullOrWhiteSpace(item.Codec);
        RadioSelectedStationFormatText.Text = (hasKbps, hasCodec) switch
        {
            (true, true) => $"{item.BitrateDisplay} / {item.Codec!.Trim().ToUpperInvariant()}",
            (true, false) => item.BitrateDisplay,
            (false, true) => item.Codec!.Trim().ToUpperInvariant(),
            _ => "Audio Stream"
        };

        RadioSearchNameInput.Text = isDirectUrl ? item.Name : CleanStationName(item.Name);
        if (focusNameInput)
        {
            RadioSearchNameInput.Focus();
            RadioSearchNameInput.SelectAll();
        }

        UpdateResultsHeading();
        ClearPreviewStatus();
        UpdateAddButtonState();
    }

    private void OnChangeSelectedStationClick(object sender, RoutedEventArgs e)
        => ClearPreviewCard(restoreSearchFocus: true);

    private void ClearPreviewCard(bool restoreSearchFocus)
    {
        DetachSelectedItem();
        _isDirectUrlSelection = false;
        ClearPreviewStatus();
        UpdatePreviewCardPlaybackState();

        RadioSearchSelectionPanel.Visibility = Visibility.Collapsed;
        RadioSearchResultsList.SelectedItem = null;
        PrimaryActionButton.IsEnabled = false;
        UpdateResultsHeading();

        if (restoreSearchFocus)
        {
            RadioSearchInput.Focus();
            RadioSearchInput.SelectAll();
        }
    }

    private void OnRadioSearchNameInputTextChanged(object sender, TextChangedEventArgs e)
    {
        HideStatusLabel(RadioSearchEditorStatusMessage);
        UpdateAddButtonState();
    }

    private void OnRadioSearchNameInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && PrimaryActionButton.IsEnabled)
        {
            ApplyRadioStationAsync().FireAndForget("RadioStationDialog.ApplyStationOnNameEnter");
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClearPreviewCard(restoreSearchFocus: true);
            e.Handled = true;
        }
    }

    private void UpdateAddButtonState()
    {
        bool hasSelection = _selectedRadioSearchResult != null;
        bool hasName = !string.IsNullOrWhiteSpace(RadioSearchNameInput.Text);
        bool validDirect = !_isDirectUrlSelection || (_lastProbeResult?.IsValid == true);
        PrimaryActionButton.IsEnabled = hasSelection && hasName && validDirect;
    }

    private string GetSelectedCategoryId()
    {
        if (RadioCategoryComboBox.SelectedItem is RadioCategory cat && !string.IsNullOrWhiteSpace(cat.Id))
            return cat.Id;
        if (RadioCategoryComboBox.SelectedValue is string val && !string.IsNullOrWhiteSpace(val))
            return val;
        return _initialRadioCategoryId ?? "ambient";
    }

    private async Task ApplyRadioStationAsync()
    {
        if (_selectedRadioSearchResult is not { } selected)
        {
            ShowStatusLabel(RadioSearchEditorStatusMessage, "Please select a station first.");
            return;
        }

        string chosenName = RadioSearchNameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(chosenName))
        {
            ShowStatusLabel(RadioSearchEditorStatusMessage, "Please enter a station name.");
            RadioSearchNameInput.Focus();
            return;
        }

        if (_isDirectUrlSelection && (_lastProbeResult == null || !_lastProbeResult.IsValid))
        {
            ShowStatusLabel(RadioSearchEditorStatusMessage, _lastProbeResult?.ErrorMessage ?? "Stream validation has not completed.");
            return;
        }

        string categoryId = GetSelectedCategoryId();
        var stationToAdd = new RadioStation
        {
            Id = $"custom_{Guid.NewGuid():N}",
            Name = chosenName,
            StreamUrl = selected.ResolvedStreamUrl.Trim(),
            BitrateKbps = selected.BitrateKbps > 0 ? selected.BitrateKbps : 128,
            Category = categoryId,
            Icon = "HeadphonesSoundWave24",
            IsCustom = true,
            ApiStationUuid = _isDirectUrlSelection ? null : selected.StationUuid,
            Codec = selected.Codec
        };

        PrimaryActionButton.IsEnabled = false;
        try
        {
            await RadioCatalogService.Instance.AddCustomStationAsync(stationToAdd, categoryId);
            _radioStationResult = stationToAdd;
            _previewController.Stop();
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "RadioStationDialog.AddCustomStation");
            UpdateAddButtonState();
            ShowStatusLabel(RadioSearchEditorStatusMessage, "Couldn't save station. Try again.");
        }
    }

    private async void OnPrimaryActionButtonClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplyRadioStationAsync();
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "RadioStationDialog.OnPrimaryActionButtonClick");
        }
    }

    #endregion

    #region Status & Error Banners

    private void OnPreviewError(object? sender, string msg)
    {
        Dispatcher.InvokeAsync(() =>
        {
            ShowPreviewError(msg);
            UpdatePreviewCardPlaybackState();
        }).FireAndForget("RadioStationDialog.PreviewError");
    }

    private void ShowPreviewError(string message)
    {
        _previewBannerGeneration++;
        _previewErrorFadeTimer?.Stop();

        ShowStatusLabel(RadioSearchStatusMessage, message);
        if (RadioSearchSelectionPanel.Visibility == Visibility.Visible)
        {
            ShowStatusLabel(RadioSearchEditorStatusMessage, message);
        }

        if (_previewErrorFadeTimer == null)
        {
            _previewErrorFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
            _previewErrorFadeTimer.Tick += OnPreviewErrorFadeTimerTick;
        }
        _previewErrorFadeTimer.Start();
    }

    private void OnPreviewErrorFadeTimerTick(object? sender, EventArgs e)
    {
        _previewErrorFadeTimer?.Stop();
        long generation = _previewBannerGeneration;
        FadeOutAndCollapse(RadioSearchStatusMessage, generation);
        FadeOutAndCollapse(RadioSearchEditorStatusMessage, generation);
    }

    private void FadeOutAndCollapse(TextBlock label, long generation)
    {
        if (label.Visibility != Visibility.Visible) return;
        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (_previewBannerGeneration == generation)
            {
                HideStatusLabel(label);
            }
        };
        label.BeginAnimation(OpacityProperty, anim);
    }

    private static void ShowStatusLabel(TextBlock label, string message)
    {
        label.BeginAnimation(OpacityProperty, null);
        label.Opacity = 1.0;
        label.Text = message;
        label.Foreground = ThemeTokens.StatusErrorBrush;
        label.Visibility = Visibility.Visible;
    }

    private static void HideStatusLabel(TextBlock? label)
    {
        if (label == null) return;
        label.BeginAnimation(OpacityProperty, null);
        label.Opacity = 1.0;
        label.Visibility = Visibility.Collapsed;
    }

    private void ClearPreviewStatus()
    {
        _previewBannerGeneration++;
        _previewErrorFadeTimer?.Stop();
        HideStatusLabel(RadioSearchStatusMessage);
        HideStatusLabel(RadioSearchEditorStatusMessage);
    }

    #endregion

    #region Helpers & Favicons

    private async Task LoadLinkFaviconAsync(string url, System.Windows.Controls.Image targetImage, UIElement fallbackIcon)
    {
        try
        {
            var result = await WebFaviconService.GetFaviconPathAsync(url).ConfigureAwait(false);
            string? iconPath = result.IconPath;
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
            {
                var bmp = MetroHub.Presentation.Converters.IconPathToBitmapConverter.LoadClampedIcon(iconPath, 32);
                if (bmp != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        targetImage.Source = bmp;
                        targetImage.Visibility = Visibility.Visible;
                        fallbackIcon.Visibility = Visibility.Collapsed;
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "RadioStationDialog.LoadLinkFavicon");
        }
    }

    private static readonly SearchValues<string> s_codecHlsKeywords = SearchValues.Create(["mpegurl", "m3u8"], StringComparison.OrdinalIgnoreCase);
    private static readonly SearchValues<string> s_codecOggKeywords = SearchValues.Create(["ogg", "opus"], StringComparison.OrdinalIgnoreCase);
    private static readonly SearchValues<string> s_codecMp3Keywords = SearchValues.Create(["mpeg", "mp3"], StringComparison.OrdinalIgnoreCase);

    private static string? InferCodecFromContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        ReadOnlySpan<char> ct = contentType.AsSpan();
        if (ct.ContainsAny(s_codecHlsKeywords)) return "HLS";
        if (ct.Contains("aac", StringComparison.OrdinalIgnoreCase)) return "AAC";
        if (ct.ContainsAny(s_codecOggKeywords)) return "OGG";
        if (ct.Contains("flac", StringComparison.OrdinalIgnoreCase)) return "FLAC";
        if (ct.ContainsAny(s_codecMp3Keywords)) return "MP3";
        return null;
    }

    [GeneratedRegex(@"\s*[\(\[\{]\s*(?:\d+\s*[kK](?:bps)?)?\s*(?:mp3|aac\+?|ogg|flac|opus|hd|hq|audio|stream)?\s*[\)\]\}]", RegexOptions.IgnoreCase)]
    private static partial Regex BitrateBracketRegex();

    [GeneratedRegex(@"\s*\|\s*\d+\s*(?:k|kbps|kbit|aac|mp3|ogg|opus).*$", RegexOptions.IgnoreCase)]
    private static partial Regex PipeBitrateRegex();

    [GeneratedRegex(@"\s*-\s*(?:online|live stream|stream|webradio)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex StreamSuffixRegex();

    [GeneratedRegex(@"^[+#]\s*")]
    private static partial Regex LeadingSymbolRegex();

    internal static string CleanStationName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        s = LeadingSymbolRegex().Replace(s, string.Empty);
        s = BitrateBracketRegex().Replace(s, string.Empty);
        s = PipeBitrateRegex().Replace(s, string.Empty);
        s = StreamSuffixRegex().Replace(s, string.Empty);
        s = s.Trim();
        return s.Length > 0 ? s : raw.Trim();
    }

    private void CancelPendingSearch()
    {
        _radioSearchCts?.Cancel();
        _radioSearchCts?.Dispose();
        _radioSearchCts = null;
    }

    private void CancelPendingProbe()
    {
        _radioProbeCts?.Cancel();
        _radioProbeCts?.Dispose();
        _radioProbeCts = null;
    }

    #endregion

    #region Categories Management & Drag-Drop Reordering

    private void OnNewCategoryTextBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (AddCategoryButton == null || NewCategoryNameTextBox == null) return;
        AddCategoryButton.Tag = !string.IsNullOrWhiteSpace(NewCategoryNameTextBox.Text) ? "Active" : null;
    }

    private void OnNewCategoryTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CategoryViewModel.AddCategoryCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRowCategoryIconButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button && button.DataContext is RadioCategoryItemViewModel item)
        {
            RowIconPickerPopup.PlacementTarget = button;
            RowIconPickerPopup.Tag = item;
            RowIconPickerPopup.IsOpen = true;
        }
    }

    private void OnRowIconPickerItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.DataContext is RadioSymbolItem symbolItem && RowIconPickerPopup.Tag is RadioCategoryItemViewModel targetItem)
        {
            CategoryViewModel.UpdateRowIconAsync(targetItem, symbolItem).FireAndForget("RadioStationDialog.UpdateRowIcon");
            RowIconPickerPopup.IsOpen = false;
            RowIconPickerPopup.Tag = null;
        }
    }

    private void OnCategoryNameTextBlockMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement elem && elem.DataContext is RadioCategoryItemViewModel item)
        {
            CategoryViewModel.BeginRenameCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnInlineRenameTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible)
        {
            tb.Focus();
            tb.SelectAll();
        }
    }

    private void OnInlineRenameTextBoxIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible)
        {
            Dispatcher.InvokeAsync(() =>
            {
                tb.Focus();
                tb.SelectAll();
            }, DispatcherPriority.Input).FireAndForget("RadioStationDialog.FocusRename");
        }
    }

    private void OnInlineRenameTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is RadioCategoryItemViewModel item)
        {
            if (e.Key == Key.Enter)
            {
                CategoryViewModel.CommitRenameCommand.Execute(item);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CategoryViewModel.CancelRenameCommand.Execute(item);
                e.Handled = true;
            }
        }
    }

    private void OnInlineRenameTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is RadioCategoryItemViewModel item && item.IsRenaming)
        {
            CategoryViewModel.CommitRenameCommand.Execute(item);
        }
    }

    private void OnDialogPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var renamingItem = CategoryViewModel.Categories.FirstOrDefault(c => c.IsRenaming);
        if (renamingItem == null) return;

        var current = e.OriginalSource as DependencyObject;
        while (current != null && current is not Window)
        {
            if (current is TextBox tb && ReferenceEquals(tb.DataContext, renamingItem)) return;
            if (current is FrameworkElement { Name: "InlineRenameCancelButton" })
            {
                CategoryViewModel.CancelRenameCommand.Execute(renamingItem);
                return;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : (current is FrameworkContentElement fce ? fce.Parent : LogicalTreeHelper.GetParent(current));
        }

        CategoryViewModel.CommitRenameCommand.Execute(renamingItem);
    }

    private Point _dragStartPoint;
    private FrameworkElement? _draggedElement;
    private RadioCategoryItemViewModel? _draggedItem;

    private void OnRowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveElement(e.OriginalSource as DependencyObject)
            || sender is not FrameworkElement { DataContext: RadioCategoryItemViewModel item } row
            || item.IsPendingDelete || item.IsRenaming)
        {
            _draggedElement = null;
            _draggedItem = null;
            return;
        }

        _dragStartPoint = e.GetPosition(null);
        _draggedElement = row;
        _draggedItem = item;
    }

    private void OnRowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedElement == null || _draggedItem == null)
            return;

        Vector diff = e.GetPosition(null) - _dragStartPoint;
        if (Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance &&
            Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance)
            return;

        var element = _draggedElement;
        var item = _draggedItem;
        element.Opacity = 0.35;
        try
        {
            DragDrop.DoDragDrop(element, item, DragDropEffects.Move);
        }
        finally
        {
            element.Opacity = 1.0;
            _draggedElement = null;
            _draggedItem = null;
            ClearDropIndicators(element);
        }
    }

    private void OnRowPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _draggedElement = null;
        _draggedItem = null;
    }

    private void OnRowDragOver(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement targetRow
            && targetRow.DataContext is RadioCategoryItemViewModel targetItem
            && e.Data.GetData(typeof(RadioCategoryItemViewModel)) is RadioCategoryItemViewModel droppedItem
            && droppedItem != targetItem)
        {
            SetRowIndicators(targetRow, e.GetPosition(targetRow).Y < targetRow.ActualHeight / 2.0);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        if (sender is FrameworkElement row) ClearDropIndicators(row);
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnRowDragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement row) ClearDropIndicators(row);
    }

    private void OnRowDrop(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement targetRow)
        {
            ClearDropIndicators(targetRow);

            if (targetRow.DataContext is RadioCategoryItemViewModel targetItem
                && e.Data.GetData(typeof(RadioCategoryItemViewModel)) is RadioCategoryItemViewModel droppedItem
                && droppedItem != targetItem)
            {
                int oldIndex = CategoryViewModel.Categories.IndexOf(droppedItem);
                int targetIndex = CategoryViewModel.Categories.IndexOf(targetItem);
                if (oldIndex >= 0 && targetIndex >= 0)
                {
                    bool dropAbove = e.GetPosition(targetRow).Y < targetRow.ActualHeight / 2.0;
                    int newIndex = dropAbove
                        ? (oldIndex < targetIndex ? targetIndex - 1 : targetIndex)
                        : (oldIndex < targetIndex ? targetIndex : targetIndex + 1);

                    if (newIndex >= 0 && newIndex < CategoryViewModel.Categories.Count && newIndex != oldIndex)
                    {
                        CategoryViewModel.ReorderCategory(oldIndex, newIndex).FireAndForget("RadioStationDialog.OnRowDrop");
                    }
                }
            }
        }
        e.Handled = true;
    }

    private static bool IsInteractiveElement(DependencyObject? element)
    {
        while (element != null && element is not Window)
        {
            if (element is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.Primitives.Popup)
                return true;

            if (element is FrameworkElement { Name: "RowRootBorder" }) break;

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : (element is FrameworkContentElement fce ? fce.Parent : LogicalTreeHelper.GetParent(element));
        }
        return false;
    }

    private static void SetRowIndicators(FrameworkElement row, bool topActive)
    {
        if (row.FindName("PART_TopIndicator") is FrameworkElement top)
            top.Visibility = topActive ? Visibility.Visible : Visibility.Collapsed;
        if (row.FindName("PART_BottomIndicator") is FrameworkElement bottom)
            bottom.Visibility = topActive ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void ClearDropIndicators(FrameworkElement row)
    {
        if (row.FindName("PART_TopIndicator") is FrameworkElement top) top.Visibility = Visibility.Collapsed;
        if (row.FindName("PART_BottomIndicator") is FrameworkElement bottom) bottom.Visibility = Visibility.Collapsed;
    }

    #endregion
}
