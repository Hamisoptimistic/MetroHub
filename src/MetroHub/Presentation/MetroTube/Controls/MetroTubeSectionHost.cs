using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace MetroHub.Presentation.MetroTube.Controls;

/// <summary>
/// Reusable titled horizontal section slot with pager buttons and vertical-first wheel handling.
/// Implemented as a templated ContentControl so caller x:Name bindings stay in the caller's scope.
/// </summary>
[TemplatePart(Name = PartScrollViewer, Type = typeof(ScrollViewer))]
[TemplatePart(Name = PartPrevButton, Type = typeof(ButtonBase))]
[TemplatePart(Name = PartNextButton, Type = typeof(ButtonBase))]
public sealed class MetroTubeSectionHost : ContentControl
{
    private const string PartScrollViewer = "PART_ScrollViewer";
    private const string PartPrevButton = "PART_PrevButton";
    private const string PartNextButton = "PART_NextButton";

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(
            nameof(Title),
            typeof(string),
            typeof(MetroTubeSectionHost),
            new PropertyMetadata(string.Empty, propertyChangedCallback: null, coerceValueCallback: (_, value) =>
                value is string s ? s.ToLowerInvariant() : string.Empty));

    public static readonly DependencyProperty ScrollStepProperty =
        DependencyProperty.Register(nameof(ScrollStep), typeof(double), typeof(MetroTubeSectionHost), new PropertyMetadata(528.0));

    private static readonly DependencyProperty AnimatedOffsetProperty =
        DependencyProperty.Register(
            "AnimatedOffset",
            typeof(double),
            typeof(MetroTubeSectionHost),
            new PropertyMetadata(0.0, OnAnimatedOffsetChanged));

    private ScrollViewer? _scrollViewer;
    private ButtonBase? _prevButton;
    private ButtonBase? _nextButton;
    private bool _isDragging;
    private double _dragStartX;
    private double _dragStartOffset;

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public double ScrollStep
    {
        get => (double)GetValue(ScrollStepProperty);
        set => SetValue(ScrollStepProperty, value);
    }

    public override void OnApplyTemplate()
    {
        DetachTemplateParts();
        base.OnApplyTemplate();

        _scrollViewer = GetTemplateChild(PartScrollViewer) as ScrollViewer;
        _prevButton = GetTemplateChild(PartPrevButton) as ButtonBase;
        _nextButton = GetTemplateChild(PartNextButton) as ButtonBase;

        if (_prevButton != null) _prevButton.Click += OnPreviousClick;
        if (_nextButton != null) _nextButton.Click += OnNextClick;
        if (_scrollViewer != null)
        {
            _scrollViewer.PreviewMouseWheel += OnHorizontalScrollPreviewMouseWheel;
            _scrollViewer.PreviewMouseLeftButtonDown += OnTrackPointerDown;
            _scrollViewer.PreviewMouseMove += OnTrackPointerMove;
            _scrollViewer.PreviewMouseLeftButtonUp += OnTrackPointerUp;
            _scrollViewer.LostMouseCapture += OnTrackLostMouseCapture;
        }
    }

    private void DetachTemplateParts()
    {
        if (_prevButton != null) _prevButton.Click -= OnPreviousClick;
        if (_nextButton != null) _nextButton.Click -= OnNextClick;
        if (_scrollViewer != null)
        {
            _scrollViewer.PreviewMouseWheel -= OnHorizontalScrollPreviewMouseWheel;
            _scrollViewer.PreviewMouseLeftButtonDown -= OnTrackPointerDown;
            _scrollViewer.PreviewMouseMove -= OnTrackPointerMove;
            _scrollViewer.PreviewMouseLeftButtonUp -= OnTrackPointerUp;
            _scrollViewer.LostMouseCapture -= OnTrackLostMouseCapture;
        }
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        if (_scrollViewer == null) return;
        double step = Math.Max(ScrollStep, _scrollViewer.ViewportWidth * 0.75);
        AnimateHorizontalOffset(_scrollViewer.HorizontalOffset - step);
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_scrollViewer == null) return;
        double step = Math.Max(ScrollStep, _scrollViewer.ViewportWidth * 0.75);
        AnimateHorizontalOffset(_scrollViewer.HorizontalOffset + step);
    }

    private void AnimateHorizontalOffset(double target)
    {
        if (_scrollViewer == null || _scrollViewer.ScrollableWidth <= 0) return;

        double clamped = Math.Clamp(target, 0, _scrollViewer.ScrollableWidth);
        double start = _scrollViewer.HorizontalOffset;
        if (Math.Abs(clamped - start) < 0.5) return;

        var anim = new DoubleAnimation(start, clamped, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(anim, 120);
        BeginAnimation(AnimatedOffsetProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnAnimatedOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MetroTubeSectionHost host && host._scrollViewer != null)
        {
            host._scrollViewer.ScrollToHorizontalOffset((double)e.NewValue);
        }
    }

    private void OnHorizontalScrollPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_scrollViewer == null) return;

        // Shift + Wheel scrolls horizontally; normal wheel bubbles up to page vertical ScrollViewer.
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.None)
        {
            if (_scrollViewer.ScrollableWidth <= 0) return;
            BeginAnimation(AnimatedOffsetProperty, null);
            _scrollViewer.ScrollToHorizontalOffset(
                Math.Clamp(_scrollViewer.HorizontalOffset - e.Delta, 0, _scrollViewer.ScrollableWidth));
            e.Handled = true;
            return;
        }

        if (Parent is UIElement parent)
        {
            e.Handled = true;
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = sender
            };
            parent.RaiseEvent(forwarded);
        }
    }

    private void OnTrackPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (_scrollViewer == null || _scrollViewer.ScrollableWidth <= 0) return;
        BeginAnimation(AnimatedOffsetProperty, null);
        _isDragging = true;
        _dragStartX = e.GetPosition(this).X;
        _dragStartOffset = _scrollViewer.HorizontalOffset;
        _scrollViewer.CaptureMouse();
        _scrollViewer.Cursor = Cursors.ScrollWE;
    }

    private void OnTrackPointerMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || _scrollViewer == null) return;
        double deltaX = e.GetPosition(this).X - _dragStartX;
        _scrollViewer.ScrollToHorizontalOffset(
            Math.Clamp(_dragStartOffset - deltaX, 0, _scrollViewer.ScrollableWidth));
    }

    private void OnTrackPointerUp(object sender, MouseButtonEventArgs e) => EndDrag();

    private void OnTrackLostMouseCapture(object sender, MouseEventArgs e) => EndDrag();

    private void EndDrag()
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (_scrollViewer != null)
        {
            _scrollViewer.Cursor = null;
            if (_scrollViewer.IsMouseCaptured)
            {
                _scrollViewer.ReleaseMouseCapture();
            }
        }
    }
}
