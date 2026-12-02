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
    private int _frameStride = 1;
    private int _renderTickCount;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;

    /// <summary>
    /// Computes an integer v-sync divider so high-refresh displays (>= 90 Hz) pace ambient shaders
    /// cleanly at 45-75 FPS without frame-beat judder.
    /// </summary>
    internal static int ComputeFrameStride(int refreshHz) =>
        refreshHz >= 90 ? Math.Max(2, (int)Math.Round(refreshHz / 60.0)) : 1;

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
        _renderTickCount = 0;
        _lastRenderingTime = TimeSpan.MinValue;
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

        _frameStride = ComputeFrameStride(NativeMethods.GetScreenRefreshRate());
        _renderTickCount = 0;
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
        _renderTickCount = 0;
        _lastRenderingTime = TimeSpan.MinValue;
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

            if (_frameStride > 1 && !_isDraggingPlanet && (_renderTickCount++ % _frameStride != 0))
            {
                return;
            }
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
