using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Single-pane modal dialog for resolving, previewing, switching, and removing online video wallpapers.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle disposes the ViewModel via OnClosed.")]
public sealed partial class OnlineVideoDialog : MetroDialog
{
    private readonly OnlineVideoDialogViewModel _viewModel;

    protected override IInputElement? InitialFocusedElement => UrlInputBox;

    public OnlineVideoDialog()
        : this(new OnlineVideoDialogViewModel())
    {
    }

    internal OnlineVideoDialog(OnlineVideoDialogViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
        InitializeComponent();
    }

    public static void Show(Window? owner)
    {
        Window? effectiveOwner = owner ?? Application.Current?.MainWindow;
        var dlg = new OnlineVideoDialog
        {
            Owner = effectiveOwner
        };
        dlg.ApplyResponsiveSize();
        dlg.ShowDialog();
    }

    private void ApplyResponsiveSize()
    {
        Window? screenRef = Application.Current?.MainWindow;
        double availW = screenRef is { ActualWidth: > 400 } ? screenRef.ActualWidth : SystemParameters.WorkArea.Width;
        double availH = screenRef is { ActualHeight: > 300 } ? screenRef.ActualHeight : SystemParameters.WorkArea.Height;
        Width = Math.Min(1060, Math.Max(780, Math.Round(availW * 0.88)));
        Height = Math.Min(700, Math.Max(520, Math.Round(availH * 0.88)));
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnSearchClick(object sender, RoutedEventArgs e)
    {
        GridScrollViewer.ScrollToTop();
        _viewModel.SearchAsync().FireAndForget("OnlineVideoDialog.SearchClick");
    }

    private void OnUrlInputKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down when _viewModel.IsSuggestionsOpen:
                e.Handled = true;
                _viewModel.MoveSuggestionSelection(1);
                break;
            case Key.Up when _viewModel.IsSuggestionsOpen:
                e.Handled = true;
                _viewModel.MoveSuggestionSelection(-1);
                break;
            case Key.Escape when _viewModel.IsSourceMenuOpen:
                e.Handled = true;
                _viewModel.IsSourceMenuOpen = false;
                break;
            case Key.Escape when _viewModel.IsSuggestionsOpen:
                e.Handled = true;
                _viewModel.CloseSuggestions();
                break;
            case Key.Enter:
                e.Handled = true;
                GridScrollViewer.ScrollToTop();
                _viewModel.AcceptSuggestionAsync().FireAndForget("OnlineVideoDialog.SearchEnter");
                break;
        }
    }

    private void OnUrlInputGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _viewModel.IsSourceMenuOpen = false;
    }

    private void OnUrlInputLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _viewModel.CloseSuggestions();
    }

    private void OnSourcePickerClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CloseSuggestions();
        _viewModel.IsSourceMenuOpen = !_viewModel.IsSourceMenuOpen;
    }

    private void OnSourcePickerLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _viewModel.IsSourceMenuOpen = false;
    }

    private void OnDropdownMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Keep focus on the input/picker and stop mouse-down from passing through to cards below.
        e.Handled = true;
    }

    private void OnSourceOptionMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } &&
            Enum.TryParse(tag, out OnlineVideoSearchSource source))
        {
            e.Handled = true;
            _viewModel.SelectSearchSource(source);
            UrlInputBox.Focus();
        }
    }

    private void OnSuggestionMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SearchSuggestionItem item })
        {
            e.Handled = true;
            GridScrollViewer.ScrollToTop();
            _viewModel.AcceptSuggestionAsync(item.Text).FireAndForget("OnlineVideoDialog.AcceptSuggestion");
        }
    }

    private void OnAddPreviewClick(object sender, RoutedEventArgs e)
    {
        _viewModel.AddPreview();
    }

    private void OnCancelPreviewClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelPreviewOrResolve();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        GridScrollViewer.ScrollToTop();
        _viewModel.InputUrl = string.Empty;
        _viewModel.ClearSearchResults();
    }

    private void OnGridScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0 || e.ExtentHeight <= e.ViewportHeight)
        {
            return;
        }

        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 300)
        {
            _viewModel.LoadMoreSearchResults();
        }
    }

    private void OnHistoryCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OnlineVideoCardItem card })
        {
            _viewModel.SelectCard(card);
        }
    }

    private void OnRemoveCardClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: OnlineVideoCardItem card })
        {
            _viewModel.RemoveCard(card);
        }
    }
}
