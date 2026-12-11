using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core.Models;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Resolution-, DPI-, and refresh-rate-invariant WinUI 3 smooth scroll behavior.
/// Uses an impulse-assisted critically damped spring in device-independent pixels (DIPs)
/// paired with per-monitor DPI scaling and GPU sub-pixel interpolation.
/// </summary>
public static class SmoothPhysicsScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothPhysicsScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    /// <summary>
    /// Distance in DIPs (1/96 inch) per standard 3-line mouse wheel notch.
    /// Default is 76.0 DIPs (independent of window size, resolution, or DPI scale).
    /// </summary>
    public static readonly DependencyProperty StepSizeProperty =
        DependencyProperty.RegisterAttached(
            "StepSize",
            typeof(double),
            typeof(SmoothPhysicsScrollBehavior),
            new PropertyMetadata(76.0));

    public static double GetStepSize(DependencyObject obj) => (double)obj.GetValue(StepSizeProperty);
    public static void SetStepSize(DependencyObject obj, double value) => obj.SetValue(StepSizeProperty, value);

    /// <summary>
    /// Critically damped spring natural frequency (omega in rad/s).
    /// Default is 19.0 (balanced natural acceleration without artificial kick).
    /// </summary>
    public static readonly DependencyProperty SmoothnessProperty =
        DependencyProperty.RegisterAttached(
            "Smoothness",
            typeof(double),
            typeof(SmoothPhysicsScrollBehavior),
            new PropertyMetadata(19.0));

    public static double GetSmoothness(DependencyObject obj) => (double)obj.GetValue(SmoothnessProperty);
    public static void SetSmoothness(DependencyObject obj, double value) => obj.SetValue(SmoothnessProperty, value);

    private static int _activeScrollingCount;
    private static volatile bool s_isGloballyEnabled;

    static SmoothPhysicsScrollBehavior()
    {
        s_isGloballyEnabled = SettingsService.Instance.Current.EnableSmoothScrolling;
        SettingsService.Instance.SettingChanged += propertyName =>
        {
            if (string.Equals(propertyName, nameof(AppSettings.EnableSmoothScrolling), StringComparison.Ordinal))
            {
                s_isGloballyEnabled = SettingsService.Instance.Current.EnableSmoothScrolling;
            }
        };
    }

    /// <summary>
    /// Global flag indicating whether smooth scrolling motion is currently active.
    /// Used by child controls (e.g. AtmosphericAuraControl) to pause expensive animations.
    /// </summary>
    public static bool IsScrolling => _activeScrollingCount > 0;

    private static readonly DependencyProperty ControllerProperty =
        DependencyProperty.RegisterAttached(
            "Controller",
            typeof(PhysicsScrollController),
            typeof(SmoothPhysicsScrollBehavior),
            new PropertyMetadata(null));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        bool enable = (bool)e.NewValue;

        if (d is ScrollViewer sv)
        {
            ApplyToScrollViewer(sv, enable);
        }
        else if (d is FrameworkElement fe)
        {
            fe.Loaded -= OnElementLoaded;
            fe.IsVisibleChanged -= OnElementIsVisibleChanged;

            if (enable)
            {
                fe.Loaded += OnElementLoaded;
                fe.IsVisibleChanged += OnElementIsVisibleChanged;
                if (fe.IsLoaded || fe.IsVisible)
                {
                    AttachToChild(fe);
                }
            }
            else
            {
                var childSv = AutoHideScrollBehavior.FindChild<ScrollViewer>(fe);
                if (childSv != null)
                {
                    ApplyToScrollViewer(childSv, false);
                }
            }
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && GetIsEnabled(fe))
        {
            AttachToChild(fe);
        }
    }

    private static void OnElementIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.IsVisible && GetIsEnabled(fe))
        {
            AttachToChild(fe);
        }
    }

    private static void AttachToChild(FrameworkElement parent)
    {
        if (!GetIsEnabled(parent)) return;

        parent.ApplyTemplate();
        var sv = AutoHideScrollBehavior.FindChild<ScrollViewer>(parent);
        if (sv != null)
        {
            InheritTuningProperties(parent, sv);
            ApplyToScrollViewer(sv, true);
        }
        else
        {
            parent.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (!GetIsEnabled(parent)) return;

                var deferredSv = AutoHideScrollBehavior.FindChild<ScrollViewer>(parent);
                if (deferredSv != null)
                {
                    InheritTuningProperties(parent, deferredSv);
                    ApplyToScrollViewer(deferredSv, true);
                }
            }).FireAndForget("SmoothPhysicsScrollBehavior.Attach");
        }
    }

    private static void InheritTuningProperties(DependencyObject parent, ScrollViewer childSv)
    {
        if (parent.ReadLocalValue(StepSizeProperty) != DependencyProperty.UnsetValue)
        {
            SetStepSize(childSv, GetStepSize(parent));
        }
        if (parent.ReadLocalValue(SmoothnessProperty) != DependencyProperty.UnsetValue)
        {
            SetSmoothness(childSv, GetSmoothness(parent));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "PhysicsScrollController lifetime is managed by ScrollViewer via ControllerProperty.")]
    private static void ApplyToScrollViewer(ScrollViewer sv, bool isEnabled)
    {
        if (isEnabled)
        {
            if (sv.GetValue(ControllerProperty) is null)
            {
                var controller = new PhysicsScrollController(sv);
                sv.SetValue(ControllerProperty, controller);
            }
        }
        else
        {
            if (sv.GetValue(ControllerProperty) is PhysicsScrollController controller)
            {
                controller.Dispose();
                sv.ClearValue(ControllerProperty);
            }
        }
    }

    public static void CancelMomentum(ScrollViewer sv)
    {
        if (sv.GetValue(ControllerProperty) is PhysicsScrollController controller)
        {
            controller.CancelMomentumAndFreeze();
        }
    }

    public static void ResetOffset(ScrollViewer sv, double offset)
    {
        if (sv.GetValue(ControllerProperty) is PhysicsScrollController controller)
        {
            controller.ResetOffset(offset);
        }
        else
        {
            sv.ScrollToVerticalOffset(offset);
        }
    }

    internal static double CalculateFallbackNotchStep(double viewportHeight, int wheelScrollLines)
    {
        if (wheelScrollLines < 0)
        {
            return viewportHeight > 0 ? viewportHeight * 0.85 : 300.0;
        }

        double baseStep = viewportHeight > 0
            ? Math.Clamp(viewportHeight * 0.12, 56.0, 110.0)
            : 76.0;
        double lineFactor = wheelScrollLines > 0 ? (wheelScrollLines / 3.0) : 1.0;
        return baseStep * lineFactor;
    }

    internal static bool IsOverNestedScrollContainer(DependencyObject? source, ScrollViewer parent)
    {
        DependencyObject? current = source;

        while (current != null && !ReferenceEquals(current, parent))
        {
            // 1. ScrollViewer (Radio, Network, and standard lists)
            if (current is ScrollViewer nestedSv && nestedSv.Visibility == Visibility.Visible)
            {
                if (nestedSv.ScrollableHeight > 0.5 || nestedSv.ScrollableWidth > 0.5)
                {
                    return true;
                }
            }
            // 2. TextBoxBase (Notepad RichTextBox and multiline text editors)
            else if (current is TextBoxBase tb && tb.Visibility == Visibility.Visible)
            {
                if (tb.ExtentHeight > tb.ViewportHeight + 0.5 ||
                    tb.ExtentWidth > tb.ViewportWidth + 0.5 ||
                    tb.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
                {
                    return true;
                }
            }

            DependencyObject? next = null;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                next = VisualTreeHelper.GetParent(current);
            }

            if (next == null)
            {
                if (current is FrameworkContentElement fce)
                {
                    next = fce.Parent;
                }
                else if (current is FrameworkElement fe)
                {
                    next = fe.Parent ?? LogicalTreeHelper.GetParent(current);
                }
                else
                {
                    next = LogicalTreeHelper.GetParent(current);
                }
            }

            current = next;
        }

        return false;
    }

    public static (double xNew, double vNew) EvaluateCriticallyDampedSpring(double x0, double v0, double omega, double dt)
    {
        if (dt <= 0.0) return (x0, v0);
        double exp = Math.Exp(-omega * dt);
        double temp = (v0 + omega * x0) * dt;
        double xNew = (x0 + temp) * exp;
        double vNew = (v0 - omega * temp) * exp;
        return (xNew, vNew);
    }

    private sealed class PhysicsScrollController : IDisposable
    {
        private readonly ScrollViewer _scrollViewer;
        private readonly TranslateTransform _overscrollTransform = new();

        // Impulse-assisted spring constants (all distances in resolution-independent DIPs):
        private const double InitialVelocityKickRatio = 0.0;  // Zero artificial kick for smooth natural acceleration
        private const double BoundarySpringOmega = 14.0;      // Edge bounce-back stiffness (rad/s)
        private const double MaxOverscrollDistance = 15.0;    // Max edge stretch in DIPs
        private const double RestPositionThreshold = 0.25;    // Cut off asymptotic crawl at sub-pixel rest
        private const double RestVelocityThreshold = 4.0;     // Velocity cutoff (<0.03 DIPs/frame at 144Hz)

        private double _currentOffset;
        private double _rawTargetOffset;
        private double _targetOffset;
        private double _velocity;

        private bool _isRenderingHooked;
        private bool _isCountedAsScrolling;
        private bool _isInternalScrollUpdate;
        private double? _pendingInternalOffset;
        private bool _isSurfaceCacheHeld;
        private TimeSpan _lastRenderArgsTime = TimeSpan.Zero;
        private long _lastWheelTimestamp;
        private bool _isTouchpadGestureActive;
        private System.Windows.Threading.DispatcherTimer? _cacheSettleTimer;

        public PhysicsScrollController(ScrollViewer scrollViewer)
        {
            _scrollViewer = scrollViewer;

            if (ScrollViewer.GetCanContentScroll(_scrollViewer))
            {
                ScrollViewer.SetCanContentScroll(_scrollViewer, false);
            }

            _currentOffset = _scrollViewer.VerticalOffset;
            _rawTargetOffset = _currentOffset;
            _targetOffset = _currentOffset;

            _scrollViewer.PreviewMouseWheel += OnPreviewMouseWheel;
            _scrollViewer.MouseWheel += OnMouseWheel;
            _scrollViewer.PreviewMouseDown += OnPreviewMouseDown;
            _scrollViewer.ScrollChanged += OnExternalScrollChanged;
            _scrollViewer.Loaded += OnLoaded;
            _scrollViewer.Unloaded += OnUnloaded;
            _scrollViewer.IsVisibleChanged += OnIsVisibleChanged;

            // Scrollbar thumb dragging bypasses the spring entirely (native WPF pixel scrolling).
            // Keep the surface cache hot for the duration of the drag so it re-composites one
            // texture instead of re-rasterizing every tile on each pointer move.
            _scrollViewer.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnThumbDragStarted), true);
            _scrollViewer.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnThumbDragCompleted), true);
            _scrollViewer.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostMouseCapture), true);
        }

        public void CancelMomentumAndFreeze()
        {
            _cacheSettleTimer?.Stop();
            if (!_isRenderingHooked) return;

            _velocity = 0.0;
            double maxScroll = _scrollViewer.ScrollableHeight;
            _currentOffset = Math.Clamp(_currentOffset, 0.0, maxScroll);
            _rawTargetOffset = _currentOffset;
            _targetOffset = _currentOffset;
            ApplyViewportOffset(_currentOffset, maxScroll, isFinalSettle: true);
            DetachRenderLoop();
        }

        public void ResetOffset(double offset)
        {
            DetachRenderLoop(releaseCacheWithDebounce: false);
            ClearSurfaceCacheImmediate();
            _velocity = 0.0;
            double maxScroll = _scrollViewer.ScrollableHeight;
            if (double.IsNaN(offset)) offset = 0.0;
            else if (double.IsPositiveInfinity(offset)) offset = maxScroll;
            double clamped = maxScroll > 0 ? Math.Clamp(offset, 0.0, maxScroll) : Math.Max(0.0, offset);
            _currentOffset = clamped;
            _rawTargetOffset = clamped;
            _targetOffset = clamped;

            bool differsFromCurrent = Math.Abs(_scrollViewer.VerticalOffset - clamped) > 1e-6;
            bool differsFromPending = _pendingInternalOffset.HasValue && Math.Abs(_pendingInternalOffset.Value - clamped) > 1e-6;
            _pendingInternalOffset = (maxScroll > 0 && differsFromCurrent)
                ? clamped
                : null;
            if (differsFromCurrent || differsFromPending || maxScroll <= 0)
            {
                _isInternalScrollUpdate = true;
                try
                {
                    _scrollViewer.ScrollToVerticalOffset(clamped);
                }
                finally
                {
                    _isInternalScrollUpdate = false;
                }
            }
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_isRenderingHooked)
            {
                CancelMomentumAndFreeze();
            }
        }

        private void OnThumbDragStarted(object sender, DragStartedEventArgs e)
        {
            if (!s_isGloballyEnabled || _isRenderingHooked) return;
            if (!IsOwnScrollBarThumb(e.OriginalSource)) return;

            AttachSurfaceCache();
        }

        private void OnThumbDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_isRenderingHooked) return;
            if (!IsOwnScrollBarThumb(e.OriginalSource)) return;

            ReleaseSurfaceCache();
        }

        private void OnLostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isRenderingHooked || !_isSurfaceCacheHeld) return;

            ReleaseSurfaceCache();
        }

        /// <summary>
        /// True when the routed <see cref="Thumb"/> belongs to this ScrollViewer's own ScrollBar
        /// template, not to a Slider or nested ScrollBar living inside the canvas content.
        /// </summary>
        private bool IsOwnScrollBarThumb(object? source)
        {
            if (source is not DependencyObject current) return false;

            DependencyObject? content = _scrollViewer.Content as DependencyObject;
            bool sawThumb = false;
            bool sawScrollBar = false;

            while (current != null && !ReferenceEquals(current, _scrollViewer))
            {
                if (ReferenceEquals(current, content)) return false;

                if (current is Thumb)
                {
                    sawThumb = true;
                }
                else if (current is ScrollBar && sawThumb)
                {
                    sawScrollBar = true;
                }

                current = current is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : (current is FrameworkElement fe
                        ? (fe.Parent ?? LogicalTreeHelper.GetParent(current))
                        : LogicalTreeHelper.GetParent(current));
            }

            return sawScrollBar;
        }

        private void OnExternalScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, _scrollViewer)) return;

            if (_isInternalScrollUpdate)
            {
                _pendingInternalOffset = null;
                return;
            }

            if (!_isRenderingHooked && e.VerticalChange != 0)
            {
                _pendingInternalOffset = null;
                _currentOffset = _scrollViewer.VerticalOffset;
                _rawTargetOffset = _currentOffset;
                _targetOffset = _currentOffset;
            }
            else if (_isRenderingHooked)
            {
                if (e.ExtentHeightChange != 0)
                {
                    if (e.VerticalChange != 0)
                    {
                        _pendingInternalOffset = null;
                    }
                    double maxScroll = _scrollViewer.ScrollableHeight;
                    _rawTargetOffset = Math.Clamp(_rawTargetOffset, 0.0, maxScroll);
                    _targetOffset = Math.Clamp(_targetOffset, 0.0, maxScroll);
                }
                else if (e.VerticalChange != 0)
                {
                    if (_pendingInternalOffset.HasValue &&
                        Math.Abs(_scrollViewer.VerticalOffset - _pendingInternalOffset.Value) <= 0.01)
                    {
                        _pendingInternalOffset = null;
                        return;
                    }

                    // Yield to external navigation (e.g. ScrollIntoView, PageDown) instead of snapping back
                    _pendingInternalOffset = null;
                    DetachRenderLoop(releaseCacheWithDebounce: false);
                    ClearSurfaceCacheImmediate();
                    _velocity = 0.0;
                    _currentOffset = _scrollViewer.VerticalOffset;
                    _rawTargetOffset = _currentOffset;
                    _targetOffset = _currentOffset;
                }
            }
        }

        private double CalculateNotchStepInDips()
        {
            // Fixed physical DIPs per wheel notch (1 DIP = 1/96 inch).
            // Automatically scales with OS DPI (100%-250%) and user's Windows WheelScrollLines setting,
            // and never changes when the window or monitor resolution changes.
            int sysLines = SystemParameters.WheelScrollLines;
            double lineFactor = sysLines > 0 ? (sysLines / 3.0) : 1.0;
            double configuredStep = Math.Max(16.0, GetStepSize(_scrollViewer));
            return configuredStep * lineFactor;
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            double maxScroll = _scrollViewer.ScrollableHeight;
            if (e.Handled || maxScroll <= 0) return;

            // Do not intercept if Ctrl is pressed (e.g. zoom in Notepad / Photos)
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) return;

            // Do not intercept if cursor is over a nested scroll container (e.g. Radio, Notepad, Network)
            if (IsOverNestedScrollContainer(e.OriginalSource as DependencyObject, _scrollViewer))
            {
                return;
            }

            if (!s_isGloballyEnabled)
            {
                // Precision Touchpad sends sub-detent deltas: let WPF handle them natively
                if (e.Delta == 0 || (Math.Abs(e.Delta) % Mouse.MouseWheelDeltaForOneLine) != 0)
                {
                    return;
                }

                double fallbackStep = -Math.Sign(e.Delta)
                    * CalculateFallbackNotchStep(_scrollViewer.ViewportHeight, SystemParameters.WheelScrollLines)
                    * (Math.Abs(e.Delta) / (double)Mouse.MouseWheelDeltaForOneLine);
                double nextOffset = Math.Clamp(_scrollViewer.VerticalOffset + fallbackStep, 0.0, maxScroll);
                if (Math.Abs(nextOffset - _scrollViewer.VerticalOffset) < 0.01)
                {
                    return;
                }

                _scrollViewer.ScrollToVerticalOffset(nextOffset);
                e.Handled = true;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double elapsedMs = _lastWheelTimestamp == 0
                ? 1000.0
                : (now - _lastWheelTimestamp) * 1000.0 / Stopwatch.Frequency;
            _lastWheelTimestamp = now;

            // Precision Touchpad sends non-120 multiples
            bool isSubDetent = (Math.Abs(e.Delta) % Mouse.MouseWheelDeltaForOneLine) != 0;
            if (isSubDetent)
            {
                _isTouchpadGestureActive = true;
            }
            else if (elapsedMs > 80.0)
            {
                _isTouchpadGestureActive = false;
            }

            if (!_isRenderingHooked)
            {
                _currentOffset = Math.Clamp(_pendingInternalOffset ?? _scrollViewer.VerticalOffset, 0.0, maxScroll);
                _rawTargetOffset = _currentOffset;
                _targetOffset = _currentOffset;
                _velocity = 0.0;
            }

            if (_isTouchpadGestureActive)
            {
                // 1:1 direct DIP tracking for Precision Touchpad
                double step = -e.Delta * 0.80;
                bool pushingTop = _currentOffset <= 0.0 && step < 0.0;
                bool pushingBottom = _currentOffset >= maxScroll && step > 0.0;

                if (pushingTop || pushingBottom)
                {
                    double stretch = pushingTop ? Math.Abs(_currentOffset) : Math.Abs(_currentOffset - maxScroll);
                    double resistance = Math.Clamp(1.0 - (stretch / MaxOverscrollDistance), 0.05, 0.45);
                    step *= resistance;
                }

                _currentOffset = Math.Clamp(_currentOffset + step, -MaxOverscrollDistance, maxScroll + MaxOverscrollDistance);
                _rawTargetOffset = Math.Clamp(_currentOffset, 0.0, maxScroll);
                _targetOffset = _rawTargetOffset;
                _velocity = 0.0;

                ApplyViewportOffset(_currentOffset, maxScroll);

                AttachRenderLoop();

                e.Handled = true;
                return;
            }

            // Mouse Wheel: Cadence boost up to 1.30x on fast flicks (< 50ms between notches)
            double cadenceMultiplier = 1.0;
            if (elapsedMs < 50.0)
            {
                cadenceMultiplier = Math.Min(1.30, 1.0 + (((50.0 - elapsedMs) / 50.0) * 0.30));
            }

            double direction = -Math.Sign(e.Delta);
            double notchCount = Math.Abs(e.Delta) / (double)Mouse.MouseWheelDeltaForOneLine;
            double deltaOffset = direction * CalculateNotchStepInDips() * notchCount * cadenceMultiplier;

            double pendingRemaining = _rawTargetOffset - _currentOffset;
            if (Math.Sign(deltaOffset) != 0 && Math.Sign(pendingRemaining) != 0 && Math.Sign(deltaOffset) != Math.Sign(pendingRemaining))
            {
                // Instant direction reversal
                _rawTargetOffset = Math.Clamp(_currentOffset, 0.0, maxScroll);
                _targetOffset = _rawTargetOffset;
                _velocity = 0.0;
            }

            double proposedTarget = _rawTargetOffset + deltaOffset;

            if (proposedTarget < 0.0 || proposedTarget > maxScroll)
            {
                double clampedTarget = Math.Clamp(proposedTarget, 0.0, maxScroll);
                double overflow = proposedTarget - clampedTarget;
                _rawTargetOffset = clampedTarget;

                // Convert boundary overflow into an elastic overscroll kick
                double currentStretch = _currentOffset < 0.0
                    ? Math.Abs(_currentOffset)
                    : (_currentOffset > maxScroll ? Math.Abs(_currentOffset - maxScroll) : 0.0);

                double resistance = Math.Clamp(1.0 - (currentStretch / MaxOverscrollDistance), 0.05, 0.38);
                double desiredStretchIncrement = Math.Clamp(overflow * 0.10 * resistance, -5.0, 5.0);
                double velocityKick = desiredStretchIncrement * BoundarySpringOmega * Math.E;

                double maxBoundaryVelocity = MaxOverscrollDistance * BoundarySpringOmega * Math.E;
                _velocity = Math.Clamp(_velocity + velocityKick, -maxBoundaryVelocity, maxBoundaryVelocity);
            }
            else
            {
                // Cap maximum pending lead at 8x step size (~600 DIPs) regardless of viewport height
                double maxLead = CalculateNotchStepInDips() * 8.0;
                double newTarget = Math.Clamp(proposedTarget, _currentOffset - maxLead, _currentOffset + maxLead);
                newTarget = Math.Clamp(newTarget, 0.0, maxScroll);

                _rawTargetOffset = newTarget;
            }

            AttachRenderLoop();
            e.Handled = true;
        }

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!s_isGloballyEnabled) return;

            // If the mouse is over any scrollable widget, swallow the bubbled event
            // so the canvas never scrolls even when the inner scrollbar reaches the bottom or top.
            if (IsOverNestedScrollContainer(e.OriginalSource as DependencyObject, _scrollViewer))
            {
                e.Handled = true;
            }
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (!s_isGloballyEnabled)
            {
                CancelMomentumAndFreeze();
                ClearSurfaceCacheImmediate();
                return;
            }

            if (e is not RenderingEventArgs renderingArgs) return;

            if (renderingArgs.RenderingTime == _lastRenderArgsTime) return;

            double dt = _lastRenderArgsTime == TimeSpan.Zero
                ? 1.0 / 120.0
                : (renderingArgs.RenderingTime - _lastRenderArgsTime).TotalSeconds;
            _lastRenderArgsTime = renderingArgs.RenderingTime;

            dt = Math.Clamp(dt, 0.001, 0.05);

            double maxScroll = _scrollViewer.ScrollableHeight;
            _rawTargetOffset = Math.Clamp(_rawTargetOffset, 0.0, maxScroll);

            // Stage 1: Smoothly chase raw wheel target to absorb 8ms-16ms USB polling jitter
            if (!_isTouchpadGestureActive)
            {
                double filterFactor = 1.0 - Math.Exp(-35.0 * dt);
                _targetOffset += (_rawTargetOffset - _targetOffset) * filterFactor;
                if (Math.Abs(_rawTargetOffset - _targetOffset) < 0.05)
                {
                    _targetOffset = _rawTargetOffset;
                }
            }
            else
            {
                _targetOffset = _rawTargetOffset;
            }

            bool isOverscrolled = _currentOffset < -0.01 || _currentOffset > maxScroll + 0.01;
            double wheelOmega = Math.Clamp(GetSmoothness(_scrollViewer), 8.0, 30.0);
            double omega = isOverscrolled ? BoundarySpringOmega : wheelOmega;

            double displacement = _currentOffset - _targetOffset;
            var (xNew, vNew) = EvaluateCriticallyDampedSpring(displacement, _velocity, omega, dt);

            _currentOffset = _targetOffset + xNew;
            _velocity = vNew;

            if (_currentOffset < -MaxOverscrollDistance)
            {
                _currentOffset = -MaxOverscrollDistance;
                if (_velocity < 0.0) _velocity = 0.0;
            }
            else if (_currentOffset > maxScroll + MaxOverscrollDistance)
            {
                _currentOffset = maxScroll + MaxOverscrollDistance;
                if (_velocity > 0.0) _velocity = 0.0;
            }

            if (Math.Abs(_rawTargetOffset - _currentOffset) < RestPositionThreshold && Math.Abs(_velocity) < RestVelocityThreshold)
            {
                _currentOffset = _rawTargetOffset;
                _targetOffset = _rawTargetOffset;
                _velocity = 0.0;
                ApplyViewportOffset(_currentOffset, maxScroll, isFinalSettle: true);
                DetachRenderLoop();
                return;
            }

            ApplyViewportOffset(_currentOffset, maxScroll);
        }

        private void ApplyViewportOffset(double offset, double maxScroll, bool isFinalSettle = false)
        {
            double inBounds = Math.Clamp(offset, 0.0, maxScroll);
            double overscroll = offset - inBounds;

            // Keep ScrollViewer layout on whole DIPs during motion and carry the fractional
            // remainder on the GPU TranslateTransform so UseLayoutRounding="True" cannot cause
            // 1px stepping during the slow spring tail. Commit exact inBounds on settle.
            double layoutOffset = isFinalSettle ? inBounds : Math.Floor(inBounds);
            double transformY = isFinalSettle ? 0.0 : -((inBounds - layoutOffset) + overscroll);

            bool differsFromCurrent = Math.Abs(_scrollViewer.VerticalOffset - layoutOffset) > 1e-6;
            bool differsFromPending = _pendingInternalOffset.HasValue && Math.Abs(_pendingInternalOffset.Value - layoutOffset) > 1e-6;
            if (differsFromCurrent || differsFromPending)
            {
                _pendingInternalOffset = differsFromCurrent ? layoutOffset : null;
                _isInternalScrollUpdate = true;
                try
                {
                    _scrollViewer.ScrollToVerticalOffset(layoutOffset);
                }
                finally
                {
                    _isInternalScrollUpdate = false;
                }
            }

            if (_scrollViewer.Content is UIElement content)
            {
                if (!isFinalSettle)
                {
                    if (content.RenderTransform != _overscrollTransform)
                    {
                        content.RenderTransform = _overscrollTransform;
                    }
                    _overscrollTransform.Y = transformY;
                }
                else if (content.RenderTransform == _overscrollTransform)
                {
                    _overscrollTransform.Y = 0.0;
                    content.RenderTransform = null;
                }
            }
        }

        private void AttachRenderLoop()
        {
            AttachSurfaceCache();

            if (_isRenderingHooked) return;

            if (!_isCountedAsScrolling)
            {
                _isCountedAsScrolling = true;
                _activeScrollingCount++;
            }
            TileControl.SuppressRevealForScrolling();

            _lastRenderArgsTime = TimeSpan.Zero;
            CompositionTarget.Rendering += OnRendering;
            _isRenderingHooked = true;
        }

        /// <summary>
        /// Holds a single-quad surface cache over the scroll content. Independent of the physics
        /// render loop so scrollbar thumb drags can reuse it without the spring fighting the thumb.
        /// </summary>
        private void AttachSurfaceCache()
        {
            _cacheSettleTimer?.Stop();

            if (_scrollViewer.Content is UIElement content)
            {
                content.IsHitTestVisible = false;
                if (content.CacheMode == null)
                {
                    content.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false, EnableClearType = false };
                }
                _isSurfaceCacheHeld = true;
            }
        }

        private void ReleaseSurfaceCache()
        {
            if (!_isSurfaceCacheHeld) return;

            if (_scrollViewer.Content is UIElement content)
            {
                content.IsHitTestVisible = true;
                if (content.RenderTransform == _overscrollTransform)
                {
                    _overscrollTransform.Y = 0.0;
                    content.RenderTransform = null;
                }
            }
            else
            {
                _isSurfaceCacheHeld = false;
                return;
            }

            // Debounce BitmapCache teardown by 500ms (industry standard) to keep cache hot across trailing wheel detents
            if (_cacheSettleTimer == null)
            {
                _cacheSettleTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _cacheSettleTimer.Tick += OnCacheSettleTimerTick;
            }
            _cacheSettleTimer.Stop();
            _cacheSettleTimer.Start();
        }

        private void DetachRenderLoop(bool releaseCacheWithDebounce = true)
        {
            if (!_isRenderingHooked) return;

            CompositionTarget.Rendering -= OnRendering;
            _isRenderingHooked = false;
            _lastRenderArgsTime = TimeSpan.Zero;
            if (_isCountedAsScrolling)
            {
                _isCountedAsScrolling = false;
                if (_activeScrollingCount > 0) _activeScrollingCount--;
            }

            if (releaseCacheWithDebounce)
            {
                ReleaseSurfaceCache();
            }
        }

        private void ClearSurfaceCacheImmediate()
        {
            _cacheSettleTimer?.Stop();
            _isSurfaceCacheHeld = false;

            if (_scrollViewer.Content is UIElement content)
            {
                content.CacheMode = null;
                content.IsHitTestVisible = true;
                if (content.RenderTransform == _overscrollTransform)
                {
                    _overscrollTransform.Y = 0.0;
                    content.RenderTransform = null;
                }
            }
        }

        private void OnCacheSettleTimerTick(object? sender, EventArgs e)
        {
            _cacheSettleTimer?.Stop();
            if (!_isRenderingHooked && _scrollViewer.Content is UIElement content)
            {
                content.CacheMode = null;
            }
            if (!_isRenderingHooked)
            {
                _isSurfaceCacheHeld = false;
            }
        }

        private void SyncOffsetFromScrollViewer()
        {
            if (_isRenderingHooked) return;
            _currentOffset = _scrollViewer.VerticalOffset;
            _rawTargetOffset = _currentOffset;
            _targetOffset = _currentOffset;
            _velocity = 0.0;
        }

        private void Suspend()
        {
            DetachRenderLoop(releaseCacheWithDebounce: false);
            _pendingInternalOffset = null;
            ClearSurfaceCacheImmediate();
            _velocity = 0.0;
            double maxScroll = Math.Max(0.0, _scrollViewer.ScrollableHeight);
            _currentOffset = Math.Clamp(_scrollViewer.VerticalOffset, 0.0, maxScroll);
            _rawTargetOffset = _currentOffset;
            _targetOffset = _currentOffset;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            SyncOffsetFromScrollViewer();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_scrollViewer.IsVisible)
            {
                SyncOffsetFromScrollViewer();
            }
            else
            {
                Suspend();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Suspend();
        }

        public void Dispose()
        {
            Suspend();
            if (_cacheSettleTimer != null)
            {
                _cacheSettleTimer.Tick -= OnCacheSettleTimerTick;
                _cacheSettleTimer = null;
            }

            _scrollViewer.PreviewMouseWheel -= OnPreviewMouseWheel;
            _scrollViewer.MouseWheel -= OnMouseWheel;
            _scrollViewer.PreviewMouseDown -= OnPreviewMouseDown;
            _scrollViewer.ScrollChanged -= OnExternalScrollChanged;
            _scrollViewer.Loaded -= OnLoaded;
            _scrollViewer.Unloaded -= OnUnloaded;
            _scrollViewer.IsVisibleChanged -= OnIsVisibleChanged;
            _scrollViewer.RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnThumbDragStarted));
            _scrollViewer.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnThumbDragCompleted));
            _scrollViewer.RemoveHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostMouseCapture));
        }
    }
}