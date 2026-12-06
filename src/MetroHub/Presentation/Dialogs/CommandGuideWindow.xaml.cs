using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Views;
using Wpf.Ui.Controls;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Command Guide modal displaying live search prefixes, developer utilities,
/// power/tool tiles, and web search bangs. Clicking an item inserts its query into the drawer.
/// </summary>
public sealed partial class CommandGuideWindow : BorderlessFluentWindow
{
    private IDisposable? _dialogScope;
    private bool _isClosing;

    protected override bool EnableToolWindowStyle => true;

    public string? SelectedInsertText { get; private set; }

    public CommandGuideWindow(SearchSettings? settings = null)
    {
        WindowCornerPreference = WindowCornerPreference.DoNotRound;
        InitializeComponent();
        DataContext = CommandGuideCatalog.Build(settings);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _dialogScope = MainWindow.EnterDialogScope();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var workArea = NativeMethods.GetActiveMonitorWorkArea();
            if (workArea.Width <= 0 || workArea.Height <= 0)
            {
                workArea = SystemParameters.WorkArea;
            }

            if (workArea.Width > 0 && workArea.Height > 0)
            {
                Width = Math.Min(workArea.Width, Math.Min(1100, Math.Max(760, workArea.Width * 0.92)));
                Height = Math.Min(workArea.Height, Math.Min(670, Math.Max(480, workArea.Height * 0.88)));

                if (Owner != null && Owner.ActualWidth > 0 && Owner.ActualHeight > 0)
                {
                    Left = Owner.Left + (Owner.ActualWidth - Width) / 2;
                    Top = Owner.Top + (Owner.ActualHeight - Height) / 2;
                }
                else
                {
                    Left = workArea.Left + (workArea.Width - Width) / 2;
                    Top = workArea.Top + (workArea.Height - Height) / 2;
                }

                Left = Math.Max(workArea.Left, Math.Min(Left, workArea.Right - Width));
                Top = Math.Max(workArea.Top, Math.Min(Top, workArea.Bottom - Height));
            }

            int cornerPref = WindowCornerPreference switch
            {
                WindowCornerPreference.Round => NativeMethods.DWMWCP_ROUND,
                WindowCornerPreference.RoundSmall => NativeMethods.DWMWCP_ROUNDSMALL,
                _ => NativeMethods.DWMWCP_DONOTROUND
            };
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_TRANSIENTWINDOW, cornerPref);
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void OnEntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CommandGuideEntry entry } && !_isClosing)
        {
            e.Handled = true;
            _isClosing = true;
            SelectedInsertText = entry.InsertText;

            try
            {
                if (ComponentDispatcher.IsThreadModal)
                {
                    DialogResult = true;
                }
            }
            catch (InvalidOperationException ex)
            {
                Safe.Ignore(ex, "CommandGuideWindow.OnEntryClick.DialogResult");
            }

            Safe.Try(Close, "CommandGuideWindow.OnEntryClick.Close");
        }
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Dismiss();
    }

    public void Dismiss()
    {
        if (_isClosing) return;
        _isClosing = true;

        try
        {
            if (ComponentDispatcher.IsThreadModal)
            {
                DialogResult = false;
            }
        }
        catch (InvalidOperationException ex)
        {
            Safe.Ignore(ex, "CommandGuideWindow.Dismiss.DialogResult");
        }

        Safe.Try(Close, "CommandGuideWindow.Dismiss.Close");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _isClosing = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        base.OnClosed(e);
        _dialogScope?.Dispose();
        _dialogScope = null;
    }
}
