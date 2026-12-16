using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using CommunityToolkit.Mvvm.Messaging;
using MetroHub.Core.Services;
using MetroHub.Presentation.Messaging;

namespace MetroHub.Presentation.Shaders;

/// <summary>
/// Marker interface for UI controls that block shader background mouse and touch inputs.
/// </summary>
public interface IShaderInputBlocker { }

/// <summary>
/// Drives animation updates for MetroShaderEffect on WPF backdrops.
/// Manages the CompositionTarget.Rendering loop at native display refresh rates, cached aspect ratio calculations,
/// lifecycle gating (0% CPU/GPU when hidden or minimized), bounded modulo time progression, and wall-clock time in register c0.z.
/// </summary>
public sealed class BackdropShaderDriver : IDisposable
{
    private const double MaxTimeModulo = 400.0 * Math.PI;

    private readonly Window _window;
    private readonly FrameworkElement? _targetElement;
    private readonly Stopwatch _clock = new();
    private MetroShaderEffect? _activeEffect;
    private double _lastRenderTimeSeconds = -1.0;
    private double _aspectRatio = 16.0 / 9.0;
    private bool _isRendering;
    private bool _isDisposed;

    private struct InkDrop
    {
        public double X;
        public double Y;
        public double Age;
        public double Alive;
    }

    private const int InkCapacity = 24;

    private readonly InkDrop[] _inkDrops = new InkDrop[InkCapacity];
    private int _inkHead;
    private double _inkLastX = -100.0;
    private double _inkLastY = -100.0;
    private double _inkIdleTime;
    private Point _inkLastMousePos = new(-1, -1);
    private double _inkLastMouseMoveSeconds = -10.0;
    private double _inkLastTickSeconds = -1.0;
    private bool _isDraggingPlanet;
    private Point _lastDragPoint = new(-1, -1);
    private double _planetDragYaw;
    private double _planetDragVelocity;
    private double _targetMouseX = 0.5;
    private double _targetMouseY = 0.5;
    private double _smoothedMouseX = 0.5;
    private double _smoothedMouseY = 0.5;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private double _loadingElapsedSeconds;
    private double _loadingLastClockSeconds = -1.0;

    /// <summary>
    /// Indicates whether Direct3D Tier 2 (full hardware acceleration) is available.
    /// </summary>
    public static bool IsHardwareAccelerated => (RenderCapability.Tier >> 16) >= 2;

    /// <summary>
    /// Allows unit tests to bypass the hardware tier check in headless or virtualized environments.
    /// </summary>
    internal bool BypassHardwareTierCheck { get; set; }

    /// <summary>
    /// True when the CompositionTarget.Rendering render loop is active.
    /// </summary>
    public bool IsRendering => _isRendering;

    /// <summary>
    /// The currently active shader effect being driven, if any.
    /// </summary>
    public MetroShaderEffect? ActiveEffect => _activeEffect;

    /// <summary>
    /// The currently cached aspect ratio.
    /// </summary>
    public double AspectRatio => _aspectRatio;

    public BackdropShaderDriver(Window window, FrameworkElement? targetElement = null)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _targetElement = targetElement;

        _window.IsVisibleChanged += OnIsVisibleChanged;
        _window.StateChanged += OnStateChanged;
        _window.SizeChanged += OnSizeChanged;
        _window.Closed += OnWindowClosed;

        if (_targetElement != null)
        {
            _targetElement.SizeChanged += OnSizeChanged;
        }

        UpdateAspectRatio();
    }

    /// <summary>
    /// Attaches the shader effect and begins driving frames if the window is visible and hardware-accelerated.
    /// </summary>
    public void Attach(MetroShaderEffect effect)
    {
        if (_isDisposed) return;
        ArgumentNullException.ThrowIfNull(effect);

        _activeEffect = effect;
        _lastRenderTimeSeconds = -1.0;

        _window.PreviewMouseLeftButtonDown -= OnWindowMouseDown;
        _window.PreviewMouseLeftButtonUp -= OnWindowMouseUp;
        _isDraggingPlanet = false;
        _lastDragPoint = new Point(-1, -1);
        _planetDragVelocity = 0.0;
        _targetMouseX = 0.5;
        _targetMouseY = 0.5;
        _smoothedMouseX = 0.5;
        _smoothedMouseY = 0.5;
        _lastRenderingTime = TimeSpan.MinValue;
        _loadingElapsedSeconds = 0.0;
        _loadingLastClockSeconds = -1.0;
        UpdateAspectRatio();

        if (effect.HasFeature(ShaderFeatures.PaletteCycle | ShaderFeatures.DragYaw))
        {
            _window.PreviewMouseLeftButtonDown += OnWindowMouseDown;
            _window.PreviewMouseLeftButtonUp += OnWindowMouseUp;
        }

        UpdateDriverState();
    }

    /// <summary>
    /// Detaches the active shader effect and terminates the render loop immediately.
    /// </summary>
    public void Detach()
    {
        _window.PreviewMouseLeftButtonDown -= OnWindowMouseDown;
        _window.PreviewMouseLeftButtonUp -= OnWindowMouseUp;
        _isDraggingPlanet = false;
        _lastDragPoint = new Point(-1, -1);
        _planetDragVelocity = 0.0;
        _targetMouseX = 0.5;
        _targetMouseY = 0.5;
        _smoothedMouseX = 0.5;
        _smoothedMouseY = 0.5;
        _activeEffect = null;
        _inkLastTickSeconds = -1.0;
        _inkLastX = -100.0;
        _inkLastY = -100.0;
        StopRendering();
    }

    private void OnWindowMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_activeEffect == null || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;

        // Ignore clicks on foreground controls (tiles, buttons, inputs, drawers)
        if (e.OriginalSource is DependencyObject dep && IsInteractiveOrTile(dep))
        {
            return;
        }

        if (_activeEffect.HasFeature(ShaderFeatures.PaletteCycle))
        {
            _activeEffect.CyclePalette(6);
        }

        if (_activeEffect.HasFeature(ShaderFeatures.DragYaw))
        {
            _isDraggingPlanet = true;
            _lastDragPoint = e.GetPosition(_window);
            _planetDragVelocity = 0.0;
        }
    }

    private void OnWindowMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _isDraggingPlanet = false;
        _lastDragPoint = new Point(-1, -1);
    }

    private static bool IsInteractiveOrTile(DependencyObject dep)
    {
        DependencyObject? current = dep;
        while (current != null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase ||
                current is System.Windows.Controls.Primitives.TextBoxBase ||
                current is System.Windows.Controls.Primitives.ScrollBar ||
                current is System.Windows.Controls.Primitives.Thumb ||
                current is IShaderInputBlocker)
            {
                return true;
            }

            current = GetParent(current);
        }
        return false;
    }

    private static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
        {
            var parent = VisualTreeHelper.GetParent(node);
            if (parent != null) return parent;
        }

        if (node is FrameworkElement fe)
            return fe.Parent ?? fe.TemplatedParent ?? LogicalTreeHelper.GetParent(node);

        if (node is FrameworkContentElement fce)
            return fce.Parent ?? fce.TemplatedParent ?? LogicalTreeHelper.GetParent(node);

        return LogicalTreeHelper.GetParent(node);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateDriverState();

    private void OnStateChanged(object? sender, EventArgs e) => UpdateDriverState();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateAspectRatio();

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    private void UpdateAspectRatio()
    {
        double width = _targetElement?.ActualWidth ?? 0;
        double height = _targetElement?.ActualHeight ?? 0;

        if (width <= 0 || height <= 0)
        {
            width = _window.ActualWidth;
            height = _window.ActualHeight;
        }

        if (width <= 0 || height <= 0)
        {
            width = SystemParameters.PrimaryScreenWidth;
            height = SystemParameters.PrimaryScreenHeight;
        }

        double aspect = (width > 0 && height > 0 && !double.IsNaN(width) && !double.IsNaN(height))
            ? (width / height)
            : (16.0 / 9.0);

        if (double.IsNaN(aspect) || double.IsInfinity(aspect) || aspect <= 0)
        {
            aspect = 16.0 / 9.0;
        }

        _aspectRatio = aspect;
    }

    private void UpdateDriverState()
    {
        if (_isDisposed) return;

        bool canAccelerate = IsHardwareAccelerated || BypassHardwareTierCheck;
        bool shouldRender = _activeEffect != null &&
                            _window.IsVisible &&
                            _window.WindowState != WindowState.Minimized &&
                            canAccelerate;

        if (shouldRender)
        {
            StartRendering();
        }
        else
        {
            StopRendering();
        }
    }

    private void StartRendering()
    {
        if (_isRendering) return;

        _lastRenderingTime = TimeSpan.MinValue;

        _lastRenderTimeSeconds = -1.0;
        _clock.Start();
        CompositionTarget.Rendering += OnRendering;
        _isRendering = true;
        WeakReferenceMessenger.Default.Send(new ShaderActiveChangedMessage(true));
    }

    private void StopRendering()
    {
        if (!_isRendering) return;

        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        _isRendering = false;
        WeakReferenceMessenger.Default.Send(new ShaderActiveChangedMessage(false));
        _lastRenderTimeSeconds = -1.0;
        _lastRenderingTime = TimeSpan.MinValue;
        _loadingLastClockSeconds = -1.0;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_activeEffect == null)
        {
            StopRendering();
            return;
        }

        if (e is RenderingEventArgs renderingArgs)
        {
            if (renderingArgs.RenderingTime == _lastRenderingTime)
            {
                return;
            }
            _lastRenderingTime = renderingArgs.RenderingTime;
        }

        double elapsedSeconds = _clock.Elapsed.TotalSeconds;
        _lastRenderTimeSeconds = elapsedSeconds;

        double time = elapsedSeconds % MaxTimeModulo;
        double timeOfDaySeconds = DateTime.Now.TimeOfDay.TotalSeconds;
        _activeEffect.FrameState = new Point4D(time, _aspectRatio, timeOfDaySeconds, DateTime.UtcNow.TimeOfDay.TotalSeconds);

        if (_activeEffect.HasFeature(ShaderFeatures.MouseState))
        {
            UpdateMouseState();
        }

        if (_activeEffect.HasFeature(ShaderFeatures.DropArray))
        {
            UpdateInkTrail(elapsedSeconds, _aspectRatio);
        }

        if (_activeEffect.HasFeature(ShaderFeatures.LoadingDots))
        {
            double dt = _loadingLastClockSeconds >= 0.0
                ? Math.Clamp(elapsedSeconds - _loadingLastClockSeconds, 0.0, 0.05)
                : 0.0;
            _loadingLastClockSeconds = elapsedSeconds;
            _loadingElapsedSeconds += dt;
            UpdateLoadingDots(_loadingElapsedSeconds);
        }
    }

    private void UpdateMouseState()
    {
        if (_activeEffect == null) return;

        try
        {
            Point mousePos = System.Windows.Input.Mouse.GetPosition(_window);
            double width = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
            double height = _window.ActualHeight > 0 ? _window.ActualHeight : SystemParameters.PrimaryScreenHeight;

            bool isInside = false;
            try
            {
                if (_window.IsMouseOver && NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
                {
                    Point windowPos = _window.PointFromScreen(new Point(pt.X, pt.Y));
                    if (windowPos.X >= 0 && windowPos.X <= width && windowPos.Y >= 0 && windowPos.Y <= height)
                    {
                        isInside = true;
                        _targetMouseX = Math.Clamp(windowPos.X / width, 0.0, 1.0);
                        _targetMouseY = Math.Clamp(windowPos.Y / height, 0.0, 1.0);
                    }
                }
            }
            catch (Exception ex)
            {
                Safe.LogThrottled(ex, "BackdropShaderDriver.CursorPos");
                // Fallback for headless tests or unpresented window states
                if (_window.IsMouseOver && mousePos.X > 0 && mousePos.X < width && mousePos.Y > 0 && mousePos.Y < height)
                {
                    isInside = true;
                    _targetMouseX = Math.Clamp(mousePos.X / width, 0.0, 1.0);
                    _targetMouseY = Math.Clamp(mousePos.Y / height, 0.0, 1.0);
                }
            }

            if (!isInside)
            {
                // When cursor leaves the window (e.g. over taskbar), slowly and gracefully
                // drift the target back to center (0.5, 0.5) over ~3 seconds instead of zapping.
                _targetMouseX += (0.5 - _targetMouseX) * 0.015;
                _targetMouseY += (0.5 - _targetMouseY) * 0.015;
            }

            double mouseSmoothing = string.Equals(_activeEffect.ShaderName, "Meadow", StringComparison.OrdinalIgnoreCase) ? 0.12 : 0.035;
            _smoothedMouseX += (_targetMouseX - _smoothedMouseX) * mouseSmoothing;
            _smoothedMouseY += (_targetMouseY - _smoothedMouseY) * mouseSmoothing;

            double leftDown = System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed ? 1.0 : 0.0;
            if (leftDown <= 0.0)
            {
                _isDraggingPlanet = false;
                _lastDragPoint = new Point(-1, -1);
            }

            if (_isDraggingPlanet && leftDown > 0.5)
            {
                if (_lastDragPoint.X >= 0)
                {
                    double deltaX = (mousePos.X - _lastDragPoint.X) / width;
                    double targetYawDelta = deltaX * 3.5;
                    // Exponential velocity smoothing eliminates frame-to-frame mouse jitter
                    _planetDragVelocity = (_planetDragVelocity * 0.35) + (targetYawDelta * 0.65);
                    _planetDragYaw += _planetDragVelocity;
                }
                _lastDragPoint = mousePos;
            }
            else if (Math.Abs(_planetDragVelocity) > 0.0001)
            {
                _planetDragYaw += _planetDragVelocity;
                _planetDragVelocity *= 0.92;
            }

            _activeEffect.MouseState = new Point4D(_smoothedMouseX, _smoothedMouseY, leftDown, _planetDragYaw);
        }
        catch (Exception ex)
        {
            Safe.LogThrottled(ex, "BackdropShaderDriver.Tick");
            // Non-critical fallback if mouse position cannot be queried
        }
    }

    private void UpdateInkTrail(double elapsedSeconds, double aspect)
    {
        if (_activeEffect == null) return;

        double dt = _inkLastTickSeconds >= 0 ? Math.Clamp(elapsedSeconds - _inkLastTickSeconds, 0.001, 0.1) : (1.0 / 60.0);
        _inkLastTickSeconds = elapsedSeconds;

        Point mousePos = System.Windows.Input.Mouse.GetPosition(_window);
        double width = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
        double height = _window.ActualHeight > 0 ? _window.ActualHeight : SystemParameters.PrimaryScreenHeight;

        bool isInside = mousePos.X >= 0 && mousePos.X <= width && mousePos.Y >= 0 && mousePos.Y <= height;
        bool isMoving = Math.Abs(mousePos.X - _inkLastMousePos.X) > 0.5 || Math.Abs(mousePos.Y - _inkLastMousePos.Y) > 0.5;
        if (isMoving)
        {
            _inkLastMousePos = mousePos;
            _inkLastMouseMoveSeconds = elapsedSeconds;
        }

        bool isMouseDown = System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed;
        bool isPointerActive = isInside;
        double targetX, targetY;

        if (isPointerActive)
        {
            double mx = Math.Clamp(mousePos.X / width, 0.0, 1.0);
            double my = Math.Clamp(mousePos.Y / height, 0.0, 1.0);
            targetX = mx * aspect;
            targetY = 1.0 - my;
        }
        else
        {
            _inkIdleTime += dt * 0.6;
            targetX = aspect * (0.5 + 0.32 * Math.Sin(_inkIdleTime * 0.9) * Math.Cos(_inkIdleTime * 0.31));
            targetY = 0.5 + 0.28 * Math.Sin(_inkIdleTime * 1.3 + 1.0);
        }

        if (_inkLastX < -50.0)
        {
            _inkLastX = targetX;
            _inkLastY = targetY;
        }

        double dx = targetX - _inkLastX;
        double dy = targetY - _inkLastY;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        if (dist > 0.25)
        {
            _inkLastX = targetX;
            _inkLastY = targetY;
            dx = 0;
            dy = 0;
            dist = 0;
        }

        int prevHead = (_inkHead + InkCapacity - 1) % InkCapacity;
        bool canClickDrop = isMouseDown && (_inkDrops[prevHead].Age > 0.12 || dist > 0.005);

        if (dist > 0.02 || canClickDrop)
        {
            int steps = dist > 0.02 ? Math.Clamp((int)(dist / 0.02), 1, 4) : 1;
            for (int s = 1; s <= steps; s++)
            {
                double frac = (double)s / steps;
                double x = _inkLastX + dx * frac;
                double y = _inkLastY + dy * frac;
                _inkDrops[_inkHead] = new InkDrop
                {
                    X = x,
                    Y = y,
                    Age = 0.0,
                    Alive = 1.0
                };
                _inkHead = (_inkHead + 1) % InkCapacity;
            }
            _inkLastX = targetX;
            _inkLastY = targetY;
        }

        for (int i = 0; i < InkCapacity; i++)
        {
            if (_inkDrops[i].Alive > 0.0)
            {
                _inkDrops[i].Age += dt;
                if (_inkDrops[i].Age >= 8.0)
                {
                    _inkDrops[i].Alive = 0.0;
                }
            }
            _activeEffect.SetDrop(i, new Point4D(_inkDrops[i].X, _inkDrops[i].Y, _inkDrops[i].Age, _inkDrops[i].Alive));
        }
    }

    private static readonly (double X, double Y, int Q)[] LoadingMetroGrid =
    [
        ( 0.13, -0.30, 0), ( 0.30, -0.30, 0), ( 0.30, -0.13, 0), ( 0.13, -0.13, 0),
        ( 0.13,  0.13, 1), ( 0.30,  0.13, 1), ( 0.30,  0.30, 1), ( 0.13,  0.30, 1),
        (-0.13,  0.30, 2), (-0.30,  0.30, 2), (-0.30,  0.13, 2), (-0.13,  0.13, 2),
        (-0.13, -0.13, 3), (-0.30, -0.13, 3), (-0.30, -0.30, 3), (-0.13, -0.30, 3)
    ];

    private static readonly (double X, double Y, int Col)[] LoadingPlayTriangle =
    [
        (-0.09, -0.26, 1), ( 0.09, -0.17, 2), ( 0.27, -0.08, 3), ( 0.09,  0.00, 2),
        ( 0.45,  0.00, 4), ( 0.27,  0.08, 3), ( 0.09,  0.17, 2), (-0.09,  0.26, 1),
        (-0.27,  0.35, 0), (-0.27,  0.17, 0), (-0.09,  0.09, 1), (-0.27,  0.00, 0),
        (-0.09, -0.09, 1), (-0.27, -0.17, 0), (-0.27, -0.35, 0), (-0.27, -0.35, 0)
    ];

    private void UpdateLoadingDots(double elapsedSec)
    {
        if (_activeEffect == null) return;

        const double cycle = 4.8;
        const double spinRate = (Math.PI * 4.0) / cycle;
        const double rBase = 0.40;
        double t = elapsedSec % cycle;
        double squeeze = t is > 0.70 and < 0.95
            ? 1.0 - 0.10 * Math.Sin(((t - 0.70) / 0.25) * Math.PI)
            : 1.0;
        double wavePhase = (t * (Math.PI * 2.0) * 3.0) / cycle;
        double entryFade = Math.Clamp(elapsedSec / 0.18, 0.0, 1.0);
        Span<double> accents = stackalloc double[16];

        for (int i = 0; i < 16; i++)
        {
            double baseAng = (i / 16.0) * Math.PI * 2.0 - Math.PI / 2.0;
            double ringAng = baseAng + spinRate * t;
            double rx = Math.Cos(ringAng) * rBase * squeeze;
            double ry = Math.Sin(ringAng) * rBase * squeeze;

            double orbitalPulse = 0.5 + 0.5 * Math.Cos(baseAng - wavePhase);
            double ringAlpha = 0.68 + 0.28 * orbitalPulse;
            double ringAccent = 0.28 * orbitalPulse * orbitalPulse;

            double x = rx;
            double y = ry;
            double alpha = ringAlpha;
            double radius = 1.0;
            double accentMix = ringAccent;

            if (t is >= 0.90 and < 1.85)
            {
                var g = LoadingMetroGrid[i];
                double kMetro = EaseSnap(Math.Clamp((t - (0.90 + g.Q * 0.035)) / 0.36, 0.0, 1.0));
                (x, y) = SwirlLerp(rx, ry, g.X, g.Y, kMetro, 0.20);
                alpha = ringAlpha + (0.92 - ringAlpha) * kMetro;
                accentMix = ringAccent * (1.0 - kMetro);

                if (t >= 1.32)
                {
                    double p = (t - 1.32) / 0.53;
                    double qCenter = g.Q / 4.0 + 0.12;
                    double diff = (p - qCenter) / 0.16;
                    double qPulse = Math.Exp(-(diff * diff));
                    double breath = 1.0 + 0.06 * Math.Sin(p * Math.PI);
                    x *= breath;
                    y *= breath;
                    alpha = 0.74 + 0.26 * qPulse;
                    radius = 0.95 + 0.15 * qPulse;
                    accentMix = 0.40 * qPulse;
                }
            }
            else if (t is >= 1.85 and < 2.95)
            {
                var g = LoadingMetroGrid[i];
                var pt = LoadingPlayTriangle[i];
                double kPlay = EaseSnap(Math.Clamp((t - (1.85 + pt.Col * 0.035)) / 0.36, 0.0, 1.0));
                (x, y) = SwirlLerp(g.X, g.Y, pt.X, pt.Y, kPlay, -0.18);
                alpha = 0.92;

                if (i == 15)
                {
                    double hide = 1.0 - Math.Clamp((t - 1.90) / 0.18, 0.0, 1.0);
                    alpha *= hide;
                    radius *= hide;
                }
                else if (t >= 2.28)
                {
                    double sweep = (t - 2.28) / 0.67;
                    double colNorm = pt.Col / 4.0;
                    double diff = (sweep - colNorm) / 0.22;
                    double pulse = Math.Exp(-(diff * diff));
                    alpha = 0.72 + 0.28 * pulse;
                    radius = 0.95 + 0.15 * pulse;
                    accentMix = (i == 4 ? 0.55 : 0.24) * pulse;
                }
            }
            else if (t is >= 2.95 and < 3.60)
            {
                var pt = LoadingPlayTriangle[i];
                double kExit = EaseInOutCubic(Math.Clamp((t - (2.95 + (i / 16.0) * 0.10)) / 0.45, 0.0, 1.0));
                (x, y) = SwirlLerp(pt.X, pt.Y, rx, ry, kExit, 0.22);
                double startAlpha = i == 15 ? 0.0 : 0.90;
                alpha = startAlpha + (ringAlpha - startAlpha) * kExit;
                radius = i == 15 ? kExit : 1.0;
                accentMix = ringAccent * kExit;
            }

            alpha *= entryFade;
            _activeEffect.SetDrop(i, new Point4D(x, y, Math.Clamp(alpha, 0.0, 1.0), Math.Clamp(radius, 0.0, 1.0)));
            accents[i] = Math.Clamp(accentMix, 0.0, 1.0);
        }

        for (int g = 0; g < 4; g++)
        {
            int b = g * 4;
            _activeEffect.SetDrop(16 + g, new Point4D(accents[b], accents[b + 1], accents[b + 2], accents[b + 3]));
        }
    }

    private static (double X, double Y) SwirlLerp(double x0, double y0, double x1, double y1, double t, double arc)
    {
        double dx = x1 - x0;
        double dy = y1 - y0;
        double c = Math.Sin(t * Math.PI) * arc;
        return (x0 + dx * t - dy * c, y0 + dy * t + dx * c);
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;

    private static double EaseSnap(double t)
    {
        const double c1 = 0.72;
        double u = t - 1.0;
        return 1.0 + (c1 + 1.0) * u * u * u + c1 * u * u;
    }

    private static bool IsPointerOverInteractive()
    {
        try
        {
            return System.Windows.Input.Mouse.DirectlyOver is DependencyObject hovered && IsInteractiveOrTile(hovered);
        }
        catch (Exception ex)
        {
            Safe.LogThrottled(ex, "BackdropShaderDriver.PointerOver");
            return false;
        }
    }

    /// <summary>
    /// Pumps a single animation frame update. Exposed for unit testing and deterministic verification.
    /// </summary>
    internal void Tick(bool force = true)
    {
        if (force)
        {
            _lastRenderTimeSeconds = -1.0;
            UpdateAspectRatio();
        }
        OnRendering(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        Detach();
        _window.IsVisibleChanged -= OnIsVisibleChanged;
        _window.StateChanged -= OnStateChanged;
        _window.SizeChanged -= OnSizeChanged;
        _window.Closed -= OnWindowClosed;

        if (_targetElement != null)
        {
            _targetElement.SizeChanged -= OnSizeChanged;
        }
    }
}
