using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Media;
using MetroHub.Presentation.Shaders;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Bottom edge hit-test strip inside MainWindow that coordinates the floating DWM Acrylic
/// <see cref="MediaControlOverlayWindow"/> and keeps its bounds synced with the canvas column.
/// </summary>
public sealed class MediaControlOverlayHost : UserControl, IShaderInputBlocker, IDisposable
{
    private const double HorizontalGutter = 24.0;
    private const double BottomClearance = 14.0;
    private const double BarHeight = 46.0;
    private static readonly TimeSpan ShowIntentDelay = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan LeaveGraceDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan IdleAutoHideDelay = TimeSpan.FromMilliseconds(3000);

    private readonly Border _hoverStrip;
    private readonly MediaControlOverlayControl _barControl;

    private MediaControlOverlayWindow? _overlayWindow;
    private Window? _ownerWindow;
    private OnlineMediaEngine? _mediaEngine;
    private Func<AppSettings>? _settingsProvider;
    private Func<bool>? _isDialogOpenProvider;
    private Action? _openDialogAction;

    private DispatcherTimer? _intentTimer;
    private DispatcherTimer? _graceTimer;
    private DispatcherTimer? _idleTimer;
    private Point? _lastPointerScreenPos;
    private bool _isDisposed;

    public MediaControlOverlayHost()
    {
        Height = 44;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Bottom;
        Focusable = false;
        Visibility = Visibility.Collapsed;

        _hoverStrip = new Border
        {
            Margin = new Thickness(HorizontalGutter, 0, HorizontalGutter, 0),
            Background = Brushes.Transparent
        };
        _hoverStrip.MouseEnter += OnStripMouseEnter;
        _hoverStrip.MouseLeave += OnStripMouseLeave;
        _hoverStrip.MouseMove += OnPointerMouseMove;
        Content = _hoverStrip;

        _barControl = new MediaControlOverlayControl();
        _barControl.MouseEnter += OnOverlayMouseEnter;
        _barControl.MouseLeave += OnOverlayMouseLeave;
        _barControl.MouseMove += OnPointerMouseMove;
        _barControl.InteractionCompleted += OnBarInteractionCompleted;

        SizeChanged += OnHostLayoutChanged;
    }

    public void Attach(
        OnlineMediaEngine mediaEngine,
        Func<AppSettings> settingsProvider,
        Func<bool> isDialogOpenProvider,
        Action openDialogAction)
    {
        ArgumentNullException.ThrowIfNull(mediaEngine);
        ArgumentNullException.ThrowIfNull(settingsProvider);
        ArgumentNullException.ThrowIfNull(isDialogOpenProvider);
        ArgumentNullException.ThrowIfNull(openDialogAction);

        Detach();
        _isDisposed = false;
        _mediaEngine = mediaEngine;
        _settingsProvider = settingsProvider;
        _isDialogOpenProvider = isDialogOpenProvider;
        _openDialogAction = openDialogAction;

        _barControl.Attach(mediaEngine, settingsProvider, () =>
        {
            Hide(immediate: true);
            // Defer ShowDialog until after the overlay window finishes hiding so click/capture unwinds cleanly.
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isDisposed)
                {
                    _openDialogAction?.Invoke();
                }
            }).FireAndForget("MediaControlOverlayHost.OpenDialog");
        });

        _intentTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = ShowIntentDelay
        };
        _intentTimer.Tick += OnIntentTimerTick;

        _graceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = LeaveGraceDelay
        };
        _graceTimer.Tick += OnGraceTimerTick;

        _idleTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = IdleAutoHideDelay
        };
        _idleTimer.Tick += OnIdleTimerTick;

        HookOwnerWindow();
        SettingsService.Instance.SettingChanged += OnSettingChanged;
        SyncAvailability();
    }

    public void SyncAvailability()
    {
        bool enabled = IsOverlayEnabled();
        Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (!enabled)
        {
            Hide(immediate: true);
        }
        else if (_overlayWindow is { IsVisible: true })
        {
            SyncOverlayBounds();
        }
    }

    public void Hide(bool immediate = false)
    {
        _intentTimer?.Stop();
        _idleTimer?.Stop();
        if (immediate)
        {
            _graceTimer?.Stop();
        }
        _barControl.SetActive(false);
        _overlayWindow?.HideBar();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Detach();
        SizeChanged -= OnHostLayoutChanged;
        _hoverStrip.MouseEnter -= OnStripMouseEnter;
        _hoverStrip.MouseLeave -= OnStripMouseLeave;
        _hoverStrip.MouseMove -= OnPointerMouseMove;
        _barControl.MouseEnter -= OnOverlayMouseEnter;
        _barControl.MouseLeave -= OnOverlayMouseLeave;
        _barControl.MouseMove -= OnPointerMouseMove;
        _barControl.InteractionCompleted -= OnBarInteractionCompleted;
        _barControl.Dispose();
    }

    private void Detach()
    {
        Hide(immediate: true);
        SettingsService.Instance.SettingChanged -= OnSettingChanged;
        UnhookOwnerWindow();

        if (_overlayWindow != null)
        {
            _overlayWindow.Content = null;
            _overlayWindow.ForceClose();
            _overlayWindow = null;
        }

        if (_intentTimer != null)
        {
            _intentTimer.Stop();
            _intentTimer.Tick -= OnIntentTimerTick;
            _intentTimer = null;
        }

        if (_graceTimer != null)
        {
            _graceTimer.Stop();
            _graceTimer.Tick -= OnGraceTimerTick;
            _graceTimer = null;
        }

        if (_idleTimer != null)
        {
            _idleTimer.Stop();
            _idleTimer.Tick -= OnIdleTimerTick;
            _idleTimer = null;
        }

        _lastPointerScreenPos = null;

        _mediaEngine = null;
        _settingsProvider = null;
        _isDialogOpenProvider = null;
        _openDialogAction = null;
    }

    private void HookOwnerWindow()
    {
        Window? owner = Window.GetWindow(this);
        if (owner == null || ReferenceEquals(owner, _ownerWindow)) return;

        UnhookOwnerWindow();
        _ownerWindow = owner;
        _ownerWindow.LocationChanged += OnOwnerGeometryChanged;
        _ownerWindow.SizeChanged += OnOwnerGeometryChanged;
        _ownerWindow.DpiChanged += OnOwnerDpiChanged;
        _ownerWindow.IsVisibleChanged += OnOwnerIsVisibleChanged;
        _ownerWindow.Deactivated += OnOwnerDeactivated;
    }

    private void UnhookOwnerWindow()
    {
        if (_ownerWindow == null) return;
        _ownerWindow.LocationChanged -= OnOwnerGeometryChanged;
        _ownerWindow.SizeChanged -= OnOwnerGeometryChanged;
        _ownerWindow.DpiChanged -= OnOwnerDpiChanged;
        _ownerWindow.IsVisibleChanged -= OnOwnerIsVisibleChanged;
        _ownerWindow.Deactivated -= OnOwnerDeactivated;
        _ownerWindow = null;
    }

    private bool IsOverlayEnabled()
    {
        if (_isDisposed || _settingsProvider == null) return false;
        AppSettings settings = _settingsProvider();
        return settings.ShowMediaControlOverlay && BackdropManager.IsOnlineVideoBackdrop(settings.BackdropType);
    }

    private bool IsDialogOpen() => _isDialogOpenProvider?.Invoke() ?? false;

    private void EnsureOverlayWindow()
    {
        if (_overlayWindow != null) return;
        HookOwnerWindow();
        _overlayWindow = new MediaControlOverlayWindow(_barControl);
        if (_ownerWindow != null)
        {
            _overlayWindow.Owner = _ownerWindow;
        }
    }

    private void ShowOverlay()
    {
        if (_isDisposed || !IsOverlayEnabled() || IsDialogOpen()) return;
        HookOwnerWindow();
        if (_ownerWindow is { IsVisible: false }) return;

        EnsureOverlayWindow();
        if (_overlayWindow == null) return;

        SyncOverlayBounds();
        _barControl.SetActive(true);
        _overlayWindow.ShowBar();
        RestartIdleTimer();
    }

    private void RestartIdleTimer()
    {
        if (_idleTimer == null || _overlayWindow is not { IsVisible: true }) return;
        _idleTimer.Stop();
        _idleTimer.Start();
    }

    private void SyncOverlayBounds()
    {
        if (_overlayWindow == null || !IsLoaded || ActualWidth <= 0) return;

        PresentationSource? source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget == null) return;

        Point bottomLeftScreen = PointToScreen(new Point(HorizontalGutter, ActualHeight));
        Point bottomLeftDip = source.CompositionTarget.TransformFromDevice.Transform(bottomLeftScreen);

        double width = Math.Max(360.0, ActualWidth - (HorizontalGutter * 2));
        double left = bottomLeftDip.X;
        double top = bottomLeftDip.Y - BottomClearance - BarHeight;

        _overlayWindow.Left = left;
        _overlayWindow.Top = top;
        _overlayWindow.Width = width;
        _overlayWindow.Height = BarHeight;
    }

    private void OnHostLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (_overlayWindow is { IsVisible: true })
        {
            SyncOverlayBounds();
        }
    }

    private void OnOwnerGeometryChanged(object? sender, EventArgs e)
    {
        if (_overlayWindow is { IsVisible: true })
        {
            SyncOverlayBounds();
        }
    }

    private void OnOwnerDpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (_overlayWindow is { IsVisible: true })
        {
            SyncOverlayBounds();
        }
    }

    private void OnOwnerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_ownerWindow is { IsVisible: false })
        {
            Hide(immediate: true);
        }
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e) => _barControl.CloseMenus();

    private void OnSettingChanged(string propertyName)
    {
        if (propertyName is nameof(AppSettings.BackdropType)
                         or nameof(AppSettings.ShowMediaControlOverlay)
                         or nameof(AppSettings.OnlineVideoUrl))
        {
            Dispatcher.InvokeAsync(SyncAvailability).FireAndForget("MediaControlOverlayHost.OnSettingChanged");
        }
    }

    private void OnStripMouseEnter(object sender, MouseEventArgs e)
    {
        if (!IsOverlayEnabled()) return;
        _graceTimer?.Stop();
        if (_overlayWindow is { IsVisible: true })
        {
            RestartIdleTimer();
            return;
        }
        _intentTimer?.Stop();
        _intentTimer?.Start();
    }

    private void OnStripMouseLeave(object sender, MouseEventArgs e)
    {
        if (_overlayWindow is not { IsVisible: true })
        {
            _intentTimer?.Stop();
            return;
        }

        if (IsDialogOpen() || _barControl.IsInteracting) return;
        _graceTimer?.Stop();
        _graceTimer?.Start();
    }

    private void OnIntentTimerTick(object? sender, EventArgs e)
    {
        _intentTimer?.Stop();
        if (!IsOverlayEnabled()) return;

        if (_hoverStrip.IsMouseOver || (_overlayWindow?.IsMouseOver ?? false))
        {
            ShowOverlay();
        }
    }

    private void OnOverlayMouseEnter(object sender, MouseEventArgs e)
    {
        if (!IsOverlayEnabled()) return;
        _graceTimer?.Stop();
        _intentTimer?.Stop();
        RestartIdleTimer();
    }

    private void OnOverlayMouseLeave(object sender, MouseEventArgs e)
    {
        if (IsDialogOpen() || _barControl.IsInteracting) return;
        _graceTimer?.Stop();
        _graceTimer?.Start();
    }

    private void OnPointerMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsOverlayEnabled() || sender is not Visual visual || PresentationSource.FromVisual(visual) == null)
            return;

        Point screenPos = visual.PointToScreen(e.GetPosition((IInputElement)visual));
        if (_lastPointerScreenPos is { } prev &&
            Math.Abs(screenPos.X - prev.X) < 1.0 &&
            Math.Abs(screenPos.Y - prev.Y) < 1.0)
        {
            return;
        }

        _lastPointerScreenPos = screenPos;

        if (_overlayWindow is { IsVisible: true })
        {
            RestartIdleTimer();
        }
        else if (_hoverStrip.IsMouseOver && _intentTimer is { IsEnabled: false })
        {
            _graceTimer?.Stop();
            _intentTimer.Start();
        }
    }

    private void OnBarInteractionCompleted()
    {
        if (_hoverStrip.IsMouseOver || (_overlayWindow?.IsMouseOver ?? false))
        {
            RestartIdleTimer();
        }
        else
        {
            _idleTimer?.Stop();
            _graceTimer?.Stop();
            _graceTimer?.Start();
        }
    }

    private void OnGraceTimerTick(object? sender, EventArgs e)
    {
        _graceTimer?.Stop();

        if (!IsOverlayEnabled())
        {
            Hide(immediate: true);
            return;
        }

        if (IsDialogOpen() || _barControl.IsInteracting) return;
        if (_hoverStrip.IsMouseOver || (_overlayWindow?.IsMouseOver ?? false)) return;

        Hide(immediate: true);
    }

    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        _idleTimer?.Stop();

        if (!IsOverlayEnabled())
        {
            Hide(immediate: true);
            return;
        }

        if (IsDialogOpen() || _barControl.IsInteracting)
        {
            RestartIdleTimer();
            return;
        }

        Hide(immediate: true);
    }
}
