using System;
using System.Windows;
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
        var dlg = new OnlineVideoDialog
        {
            Owner = owner ?? Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnSearchClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SearchAsync().FireAndForget("OnlineVideoDialog.SearchClick");
    }

    private void OnUrlInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _viewModel.SearchAsync().FireAndForget("OnlineVideoDialog.SearchEnter");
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
        _viewModel.InputUrl = string.Empty;
        _viewModel.ClearSearchResults();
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
