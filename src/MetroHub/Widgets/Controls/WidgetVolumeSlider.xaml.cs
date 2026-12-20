using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MetroHub.Presentation.Controls;

public sealed partial class WidgetVolumeSlider : UserControl
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(WidgetVolumeSlider),
            new FrameworkPropertyMetadata(50.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(
            nameof(Minimum),
            typeof(double),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(0.0, OnMinMaxChanged));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(
            nameof(Maximum),
            typeof(double),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(100.0, OnMinMaxChanged));

    public static readonly DependencyProperty StepFrequencyProperty =
        DependencyProperty.Register(
            nameof(StepFrequency),
            typeof(double),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty IsMutedProperty =
        DependencyProperty.Register(
            nameof(IsMuted),
            typeof(bool),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(false, OnIsMutedChanged));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double StepFrequency
    {
        get => (double)GetValue(StepFrequencyProperty);
        set => SetValue(StepFrequencyProperty, value);
    }

    public bool IsMuted
    {
        get => (bool)GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public static readonly DependencyProperty ProgressBrushProperty =
        DependencyProperty.Register(
            nameof(ProgressBrush),
            typeof(Brush),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(null, OnProgressBrushChanged));

    public Brush? ProgressBrush
    {
        get => (Brush?)GetValue(ProgressBrushProperty);
        set => SetValue(ProgressBrushProperty, value);
    }

    public static readonly DependencyProperty ProgressPointerOverBrushProperty =
        DependencyProperty.Register(
            nameof(ProgressPointerOverBrush),
            typeof(Brush),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(null));

    public Brush? ProgressPointerOverBrush
    {
        get => (Brush?)GetValue(ProgressPointerOverBrushProperty);
        set => SetValue(ProgressPointerOverBrushProperty, value);
    }

    public static readonly DependencyProperty IsDraggingProperty =
        DependencyProperty.Register(
            nameof(IsDragging),
            typeof(bool),
            typeof(WidgetVolumeSlider),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool IsDragging
    {
        get => (bool)GetValue(IsDraggingProperty);
        set => SetValue(IsDraggingProperty, value);
    }

    public static readonly DependencyProperty IsMouseWheelEnabledProperty =
        DependencyProperty.Register(
            nameof(IsMouseWheelEnabled),
            typeof(bool),
            typeof(WidgetVolumeSlider),
            new PropertyMetadata(true));

    public bool IsMouseWheelEnabled
    {
        get => (bool)GetValue(IsMouseWheelEnabledProperty);
        set => SetValue(IsMouseWheelEnabledProperty, value);
    }

    public event EventHandler? DragStarted;
    public event EventHandler? DragCompleted;
    public event EventHandler<double>? ValueChanged;

    private bool _isDragging;
    private System.Windows.Threading.DispatcherTimer? _dragReleaseTimer;

    public WidgetVolumeSlider()
    {
        InitializeComponent();
        Loaded += (s, e) =>
        {
            ApplyProgressBrush();
            UpdateVisuals();
            UpdateHoverState(false, isDragging: false);
        };
        IsEnabledChanged += (s, e) =>
        {
            Opacity = IsEnabled ? 1.0 : 0.4;
        };
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WidgetVolumeSlider slider)
        {
            slider.UpdateVisuals();
            slider.ValueChanged?.Invoke(slider, (double)e.NewValue);
        }
    }

    private static void OnMinMaxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WidgetVolumeSlider slider)
        {
            slider.UpdateVisuals();
        }
    }

    private static void OnIsMutedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WidgetVolumeSlider slider)
        {
            slider.UpdateMutedVisuals();
        }
    }

    private static void OnProgressBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WidgetVolumeSlider slider)
        {
            slider.ApplyProgressBrush();
        }
    }

    /// <summary>
    /// Applies the ProgressBrush (or dynamic system accent resource fallback) to the fill track.
    /// The thumb is a fixed white ring and is not tinted by the accent brush.
    /// </summary>
    private void ApplyProgressBrush()
    {
        if (ProgressFill == null) return;

        if (ProgressBrush != null)
        {
            ProgressFill.Background = ProgressBrush;
        }
        else
        {
            ProgressFill.SetResourceReference(Border.BackgroundProperty, "SystemAccentColorPrimaryBrush");
        }
    }

    private void UpdateMutedVisuals()
    {
        if (ProgressFillContainer != null) ProgressFillContainer.Opacity = IsMuted ? 0.35 : 1.0;
        if (SliderThumb != null)
        {
            SliderThumb.Opacity = IsMuted ? 0.45 : 1.0;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        if (RootContainer == null || ThumbTranslate == null || ProgressFillContainer == null || TrackUnfilledContainer == null) return;

        double width = RootContainer.ActualWidth;
        if (width <= 0) return;

        double range = Maximum - Minimum;
        if (range <= 0) range = 1.0;

        double ratio = Math.Clamp((Value - Minimum) / range, 0.0, 1.0);

        const double thumbWidth = 14.0;
        const double gap = 5.0;

        double maxThumbLeft = Math.Max(0, width - thumbWidth);
        double thumbLeft = ratio * maxThumbLeft;

        ThumbTranslate.X = thumbLeft;

        // 1. Left Progress Fill: from 0 up to (thumbLeft - gap)
        double fillWidth = Math.Max(0, thumbLeft - gap);
        ProgressFillContainer.Width = fillWidth;

        // 2. Right Unfilled Track: starts after the ring + gap, runs to end of track
        double unfilledStart = thumbLeft + thumbWidth + gap;
        double unfilledWidth = Math.Max(0, width - unfilledStart);

        TrackUnfilledContainer.Margin = new Thickness(unfilledStart, 0, 0, 0);
        TrackUnfilledContainer.Width = unfilledWidth;
    }

    private void UpdateValueFromPosition(Point pos)
    {
        double width = RootContainer.ActualWidth;
        if (width <= 0) return;

        const double thumbWidth = 14.0;
        double maxThumbLeft = width - thumbWidth;
        double ratio;
        if (maxThumbLeft > 0)
        {
            ratio = Math.Clamp((pos.X - (thumbWidth / 2.0)) / maxThumbLeft, 0.0, 1.0);
        }
        else
        {
            ratio = Math.Clamp(pos.X / width, 0.0, 1.0);
        }

        double range = Maximum - Minimum;
        double newVal = Minimum + (ratio * range);

        Value = SnapValue(newVal);
    }

    private double SnapValue(double value)
    {
        double step = StepFrequency;
        if (step > 0)
        {
            double snapped = Minimum + Math.Round((value - Minimum) / step) * step;
            return Math.Clamp(Math.Round(snapped, 4), Minimum, Maximum);
        }

        return Math.Clamp(Math.Round(value, 1), Minimum, Maximum);
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Intercept tunneling mouse down event to completely prevent parent tile activation/drag
        e.Handled = true;

        _dragReleaseTimer?.Stop();
        _isDragging = true;
        IsDragging = true;
        RootContainer.CaptureMouse();
        UpdateHoverState(true, isDragging: true);
        DragStarted?.Invoke(this, EventArgs.Empty);

        Point pt = e.GetPosition(RootContainer);
        UpdateValueFromPosition(pt);
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            e.Handled = true;
            Point pt = e.GetPosition(RootContainer);
            UpdateValueFromPosition(pt);
        }
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            e.Handled = true;
            _isDragging = false;
            RootContainer.ReleaseMouseCapture();

            bool isMouseStillOver = RootContainer.IsMouseOver;
            UpdateHoverState(isMouseStillOver, isDragging: false);
            DragCompleted?.Invoke(this, EventArgs.Empty);
            ScheduleDragRelease(650);
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsMouseWheelEnabled) return;
        e.Handled = true;
        double step = StepFrequency > 0 ? StepFrequency : (Maximum - Minimum) * 0.02;
        if (step <= 0) step = 1.0;

        double delta = e.Delta > 0 ? step : -step;
        Value = SnapValue(Value + delta);

        // Flash percentage temporarily on wheel scroll as well
        IsDragging = true;
        ScheduleDragRelease(750);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
        {
            UpdateHoverState(true, isDragging: false);
        }
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
        {
            UpdateHoverState(false, isDragging: false);
        }
    }

    private void ScheduleDragRelease(int milliseconds)
    {
        _dragReleaseTimer?.Stop();
        _dragReleaseTimer ??= new System.Windows.Threading.DispatcherTimer();
        _dragReleaseTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _dragReleaseTimer.Tick -= OnDragReleaseTimerTick;
        _dragReleaseTimer.Tick += OnDragReleaseTimerTick;
        _dragReleaseTimer.Start();
    }

    private void OnDragReleaseTimerTick(object? sender, EventArgs e)
    {
        _dragReleaseTimer?.Stop();
        IsDragging = false;
    }

    private void UpdateHoverState(bool isHovered, bool isDragging)
    {
        if (SliderThumb != null)
        {
            SliderThumb.Opacity = IsMuted ? 0.45 : 1.0;
        }

        if (ThumbScale != null)
        {
            double targetScale = (isHovered || isDragging) ? 1.15 : 1.0;
            var anim = new System.Windows.Media.Animation.DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            ThumbScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            ThumbScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }
    }
}
