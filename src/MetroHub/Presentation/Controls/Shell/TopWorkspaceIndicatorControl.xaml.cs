using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Compact GNOME-style top-center workspace pill indicator with GPU-only matrix sliding.
/// </summary>
public partial class TopWorkspaceIndicatorControl : UserControl
{
    private const double DotSize = 6.0;
    private const double EqualGap = 12.0;
    private const double SlotStep = DotSize + EqualGap; // 18px
    private const double ActivePillWidth = 20.0;
    private const double ExtraPillWidth = ActivePillWidth - DotSize; // +14px
    private const double DotButtonCenterOffset = (SlotStep - DotSize) * 0.5; // 6px inside 18px button
    private static readonly CubicEase PillSlideEase = CreateFrozenEase();

    private readonly List<(Button Button, TranslateTransform Translate)> _dotSlots = new();

    public TopWorkspaceIndicatorControl()
    {
        InitializeComponent();
        SettingsService.Instance.SettingChanged += OnSettingChanged;
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        ApplyVisibility();
    }

    private static CubicEase CreateFrozenEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        SettingsService.Instance.SettingChanged -= OnSettingChanged;
        SettingsService.Instance.SettingChanged += OnSettingChanged;
        ApplyVisibility();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        SettingsService.Instance.SettingChanged -= OnSettingChanged;
        SetWorkspaceSubscriptions(false);
    }

    private void OnSettingChanged(string propertyName)
    {
        if (propertyName != nameof(AppSettings.ShowTopWorkspaceIndicator)) return;
        Dispatcher.InvokeAsync(ApplyVisibility).FireAndForget("TopWorkspaceIndicatorControl.ApplyVisibility");
    }

    private void ApplyVisibility()
    {
        if (!SettingsService.Instance.Current.ShowTopWorkspaceIndicator)
        {
            SetWorkspaceSubscriptions(false);
            ActivePillTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ClearDotSlots();
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        SetWorkspaceSubscriptions(true);
        RebuildDots();
    }

    private void SetWorkspaceSubscriptions(bool subscribe)
    {
        var wm = WorkspaceManager.Instance;
        wm.WorkspaceChanged -= OnWorkspaceChanged;
        wm.Workspaces.CollectionChanged -= OnWorkspacesCollectionChanged;

        if (subscribe)
        {
            wm.WorkspaceChanged += OnWorkspaceChanged;
            wm.Workspaces.CollectionChanged += OnWorkspacesCollectionChanged;
        }
    }

    private void ClearDotSlots()
    {
        foreach (var slot in _dotSlots)
        {
            slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            slot.Button.BeginAnimation(OpacityProperty, null);
            TrackHost.Children.Remove(slot.Button);
        }
        _dotSlots.Clear();
    }

    private void OnWorkspacesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(RebuildDots).FireAndForget("TopWorkspaceIndicatorControl.RebuildDots");
    }

    private void OnWorkspaceChanged(WorkspaceModel incoming)
    {
        Dispatcher.InvokeAsync(() => MovePillToActive(animate: true))
                  .FireAndForget("TopWorkspaceIndicatorControl.MovePill");
    }

    private void RebuildDots()
    {
        if (Visibility != Visibility.Visible) return;

        var workspaces = WorkspaceManager.Instance.Workspaces;
        int count = workspaces.Count;
        TrackHost.Width = Math.Max(ActivePillWidth, Math.Max(0, count - 1) * SlotStep + ActivePillWidth);

        ClearDotSlots();
        var dotStyle = (Style)Resources["IndicatorDotButtonStyle"];

        for (int i = 0; i < count; i++)
        {
            var ws = workspaces[i];
            var translate = new TranslateTransform();
            var btn = new Button
            {
                Style = dotStyle,
                Tag = ws,
                RenderTransform = translate
            };
            btn.SetBinding(ToolTipProperty, new Binding(nameof(WorkspaceModel.Name)) { Source = ws });
            btn.Click += OnDotClick;
            btn.MouseEnter += OnDotMouseEnter;
            TrackHost.Children.Add(btn);
            _dotSlots.Add((btn, translate));
        }

        MovePillToActive(animate: false);
    }

    private void MovePillToActive(bool animate)
    {
        var wm = WorkspaceManager.Instance;
        int count = wm.Workspaces.Count;
        if (count == 0 || _dotSlots.Count != count)
        {
            ActivePill.Visibility = Visibility.Collapsed;
            return;
        }

        ActivePill.Visibility = Visibility.Visible;
        int activeIndex = Math.Max(0, wm.Workspaces.IndexOf(wm.ActiveWorkspace));

        bool shouldAnimate = animate && IsLoaded;
        int fps = shouldAnimate && NativeMethods.GetScreenRefreshRate() is int rate && rate > 0 ? rate : 120;
        var slideDuration = TimeSpan.FromMilliseconds(220);
        var fadeDuration = TimeSpan.FromMilliseconds(140);

        AnimateDouble(ActivePillTranslate, TranslateTransform.XProperty, activeIndex * SlotStep, shouldAnimate, slideDuration, fps);

        for (int i = 0; i < count; i++)
        {
            double dotLeft = i < activeIndex
                ? i * SlotStep
                : (i == activeIndex ? i * SlotStep + (ExtraPillWidth * 0.5) : i * SlotStep + ExtraPillWidth);

            var (btn, translate) = _dotSlots[i];
            AnimateDouble(translate, TranslateTransform.XProperty, dotLeft - DotButtonCenterOffset, shouldAnimate, slideDuration, fps);
            AnimateDouble(btn, OpacityProperty, i == activeIndex ? 0.0 : 1.0, shouldAnimate, fadeDuration, fps);
        }
    }

    private static void AnimateDouble(IAnimatable target, DependencyProperty property, double to, bool animate, TimeSpan duration, int fps)
    {
        if (!animate)
        {
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, to);
            return;
        }

        var anim = new DoubleAnimation
        {
            To = to,
            Duration = duration,
            EasingFunction = PillSlideEase
        };
        Timeline.SetDesiredFrameRate(anim, fps);
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnDotMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button { Tag: WorkspaceModel ws })
        {
            WorkspaceManager.Instance.RequestPrewarm(ws.Id);
        }
    }

    private static void OnDotClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WorkspaceModel ws })
        {
            var wm = WorkspaceManager.Instance;
            if (ws != wm.ActiveWorkspace)
            {
                wm.RequestPrewarm(ws.Id);
                wm.SwitchWorkspace(ws.Id);
            }
        }
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
    }

    private void OnIndicatorPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var wm = WorkspaceManager.Instance;
        int count = wm.Workspaces.Count;
        if (count <= 1) return;

        int current = Math.Max(0, wm.Workspaces.IndexOf(wm.ActiveWorkspace));
        int next = (current + (e.Delta < 0 ? 1 : -1) + count) % count;
        var target = wm.Workspaces[next];
        if (target != wm.ActiveWorkspace)
        {
            wm.RequestPrewarm(target.Id);
            wm.SwitchWorkspace(target.Id);
        }
        e.Handled = true;
    }
}
