using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Non-activating floating DWM Acrylic window hosting <see cref="MediaControlOverlayControl"/>
/// so GPU blur stays active over live video without stealing focus from MainWindow.
/// </summary>
internal sealed class MediaControlOverlayWindow : Window
{
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCACTIVATE = 0x0086;
    private const int MA_NOACTIVATE = 3;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint AcrylicGradientAbgr = 0x302C3036;

    private HwndSource? _hwndSource;
    private bool _allowClose;

    public MediaControlOverlayWindow(MediaControlOverlayControl content)
    {
        ArgumentNullException.ThrowIfNull(content);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        BorderThickness = new Thickness(0);
        BorderBrush = Brushes.Transparent;
        Background = Brushes.Transparent;
        Width = 740;
        Height = 46;

        // Strip default Window/FluentWindow chrome template so content fills (0,0)-(Width,Height) with zero titlebar offset.
        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        Template = new ControlTemplate(typeof(Window)) { VisualTree = presenterFactory };

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(-1),
            NonClientFrameEdges = NonClientFrameEdges.None
        });

        Content = content;
    }

    protected override System.Windows.Automation.Peers.AutomationPeer? OnCreateAutomationPeer() => null;

    public void ShowBar()
    {
        if (!IsVisible)
        {
            Show();
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.ApplyAcrylicBlurBehind(hwnd, AcrylicGradientAbgr, NativeMethods.DWMWCP_ROUND);
        }
    }

    public void HideBar()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _ = NativeMethods.SetProp(hwnd, "NonRudeHWND", new IntPtr(1));

        int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        _ = NativeMethods.SetWindowLong(
            hwnd,
            NativeMethods.GWL_EXSTYLE,
            (exStyle | NativeMethods.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~NativeMethods.WS_EX_APPWINDOW);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        if (_hwndSource?.CompositionTarget != null)
        {
            _hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        _hwndSource?.AddHook(OnOverlayWndProc);

        int disableTransitions = 1;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));
        NativeMethods.ApplyAcrylicBlurBehind(hwnd, AcrylicGradientAbgr, NativeMethods.DWMWCP_ROUND);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            HideBar();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(OnOverlayWndProc);
            _hwndSource = null;
        }
        base.OnClosed(e);
    }

    private static IntPtr OnOverlayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            case WM_ERASEBKGND:
                handled = true;
                return new IntPtr(1);
            case WM_NCACTIVATE:
                handled = true;
                return NativeMethods.DefWindowProc(hwnd, (uint)msg, new IntPtr(1), lParam);
            default:
                return IntPtr.Zero;
        }
    }
}
