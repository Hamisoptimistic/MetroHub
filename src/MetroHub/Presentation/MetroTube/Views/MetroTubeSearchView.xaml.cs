using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core.Media;
using MetroHub.Core.Services;
using MetroHub.Presentation.MetroTube.Controls;
using MetroHub.Presentation.MetroTube.ViewModels;

namespace MetroHub.Presentation.MetroTube.Views;

/// <summary>
/// Standalone MetroTube search view reusing OnlineVideoDialog's controls, shimmer skeletons, and compact rows.
/// </summary>
public sealed partial class MetroTubeSearchView : UserControl, IDisposable
{
    private const long SourceMenuReopenGuardMs = 180;

    public event Action<MetroTubeSavedItem>? ContainerOpened;

    private readonly MetroTubeSearchViewModel _vm = new();
    private long _lastSourceMenuClosedTickMs;

    public MetroTubeSearchView()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        ActiveSourceIcon.Source = TryFindResource(_vm.SelectedSource.IconKey) as ImageSource;
        BuildSourceMenu();
    }

    private void BuildSourceMenu()
    {
        SourcePickerMenu.Items.Clear();
        var secondary = TryFindResource("TextSecondaryBrush") as Brush;

        foreach (MetroTubeSourceOption option in _vm.Sources)
        {
            if (option.HasSeparatorBefore)
            {
                SourcePickerMenu.Items.Add(new Separator());
            }

            object header = option.Label;
            if (option.IsAudio)
            {
                var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                stack.Children.Add(new TextBlock { Text = option.Label, VerticalAlignment = VerticalAlignment.Center });
                stack.Children.Add(new TextBlock
                {
                    Text = "audio",
                    FontSize = 12,
                    Foreground = secondary,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                header = stack;
            }

            var item = new MenuItem
            {
                Header = header,
                Tag = option,
                Icon = TryFindResource(option.IconKey) is ImageSource icon
                    ? new Image { Source = icon, Width = 16, Height = 16, Stretch = Stretch.Uniform }
                    : null
            };
            item.Click += OnSourceMenuItemClick;
            SourcePickerMenu.Items.Add(item);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MetroTubeSearchViewModel.SelectedSource))
        {
            ActiveSourceIcon.Source = TryFindResource(_vm.SelectedSource.IconKey) as ImageSource;
        }
        else if (e.PropertyName == nameof(MetroTubeSearchViewModel.IsLoading) && _vm.IsLoading)
        {
            ResultsScrollViewer.ScrollToTop();
        }
    }

    private void OnSourceTriggerClick(object sender, RoutedEventArgs e)
    {
        _vm.CloseSuggestions();
        if (SourcePickerMenu.IsOpen)
        {
            SourcePickerMenu.IsOpen = false;
            return;
        }

        if (_lastSourceMenuClosedTickMs > 0 &&
            Environment.TickCount64 - _lastSourceMenuClosedTickMs < SourceMenuReopenGuardMs)
        {
            return;
        }

        foreach (object entry in SourcePickerMenu.Items)
        {
            if (entry is MenuItem mi && mi.Tag is MetroTubeSourceOption opt)
            {
                mi.IsChecked = ReferenceEquals(opt, _vm.SelectedSource);
            }
        }

        SourcePickerMenu.PlacementTarget = CommandBarRow;
        SourcePickerMenu.Placement = PlacementMode.Bottom;
        SourcePickerMenu.VerticalOffset = 4;
        SourcePickerMenu.IsOpen = true;
    }

    private void OnSourceMenuClosed(object sender, RoutedEventArgs e) =>
        _lastSourceMenuClosedTickMs = Environment.TickCount64;

    private void OnSourceMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: MetroTubeSourceOption option })
        {
            _vm.SelectSourceCommand.Execute(option);
            SearchInputBox.Focus();
        }
    }

    private void OnDropdownMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnSuggestionMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { DataContext: MetroTubeSuggestionItem item })
        {
            _vm.ApplySuggestionCommand.Execute(item.Text);
            e.Handled = true;
        }
    }

    private void OnClearFocusClick(object sender, RoutedEventArgs e) => SearchInputBox.Focus();

    private void OnSearchInputLostFocus(object sender, KeyboardFocusChangedEventArgs e) => _vm.CloseSuggestions();

    private void OnSearchInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && _vm.IsSuggestionsOpen)
        {
            _vm.MoveSuggestion(1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _vm.IsSuggestionsOpen)
        {
            _vm.MoveSuggestion(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _vm.SubmitCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SourcePickerMenu.IsOpen = false;
            _vm.CloseSuggestions();
            e.Handled = true;
        }
    }

    private void OnResultRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MetroTubeSearchResultItem { IsContainer: true } item })
        {
            ContainerOpened?.Invoke(item.ToSavedContainer());
        }
    }

    private void OnRowMenuRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: MetroTubeSearchResultItem item } anchor) return;
        ContextMenu menu = item.IsContainer
            ? MetroTubeRowMenu.BuildForContainer(item.ToSavedContainer(), onOpen: opened => ContainerOpened?.Invoke(opened))
            : MetroTubeRowMenu.BuildForTrack(item.ToSavedTrack());
        if (anchor is Button) MetroTubeRowMenu.OpenAt(anchor, menu);
        else anchor.ContextMenu = menu;
    }

    private void OnResultsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0) return;
        if (sender is ScrollViewer sv &&
            sv.ScrollableHeight > 0 &&
            sv.VerticalOffset >= sv.ScrollableHeight - 200)
        {
            _vm.LoadMoreIfNeededAsync().FireAndForget("MetroTubeSearchView.InfiniteScroll");
        }
    }

    public void Dispose()
    {
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Dispose();
    }
}
