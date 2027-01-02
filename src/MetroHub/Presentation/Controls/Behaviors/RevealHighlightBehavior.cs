using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MetroHub.Core.Services;
using MetroHub.Presentation.Themes;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Hover-only radial fill spotlight and cursor-tracking edge highlight for a <see cref="Border"/>
/// whose child is a <see cref="Grid"/>. Overlays are created on enter and removed after fade-out
/// so unhovered cards carry zero extra visuals or brushes.
/// </summary>
public static class RevealHighlightBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(RevealHighlightBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty VisualsProperty =
        DependencyProperty.RegisterAttached(
            "Visuals",
            typeof(RevealVisuals),
            typeof(RevealHighlightBehavior));

    private static readonly QuadraticEase SharedEase = CreateFrozenEase();

    private sealed class RevealVisuals(
        Grid grid,
        Border edge,
        RadialGradientBrush edgeBrush,
        Border? fill,
        RadialGradientBrush? fillBrush)
    {
        public readonly Grid Grid = grid;
        public readonly Border Edge = edge;
        public readonly RadialGradientBrush EdgeBrush = edgeBrush;
        public readonly Border? Fill = fill;
        public readonly RadialGradientBrush? FillBrush = fillBrush;
        public Point LastPos = new(-9999, -9999);
        public int Generation;
    }

    private static QuadraticEase CreateFrozenEase()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border host) return;

        host.MouseEnter -= OnMouseEnter;
        host.MouseMove -= OnMouseMove;
        host.MouseLeave -= OnMouseLeave;

        if ((bool)e.NewValue)
        {
            host.MouseEnter += OnMouseEnter;
            host.MouseMove += OnMouseMove;
            host.MouseLeave += OnMouseLeave;
        }
        else
        {
            DetachVisuals(host);
        }
    }

    private static RevealVisuals? GetOrCreateVisuals(Border host, bool withFill)
    {
        if (host.GetValue(VisualsProperty) is RevealVisuals existing)
        {
            return existing;
        }

        if (host.Child is not Grid grid) return null;

        var edgeBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            RadiusX = 160,
            RadiusY = 160,
            GradientStops =
            {
                new GradientStop(Colors.White, 0.0),
                new GradientStop(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF), 0.5),
                new GradientStop(Colors.Transparent, 1.0)
            }
        };

        var edge = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = edgeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = host.CornerRadius,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
            Opacity = 0
        };
        Panel.SetZIndex(edge, 10);

        Border? fill = null;
        RadialGradientBrush? fillBrush = null;
        if (withFill)
        {
            fillBrush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = 200,
                RadiusY = 200,
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x35, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 0.5),
                    new GradientStop(Colors.Transparent, 1.0)
                }
            };

            fill = new Border
            {
                Background = fillBrush,
                CornerRadius = host.CornerRadius,
                IsHitTestVisible = false,
                Opacity = 0
            };
            Panel.SetZIndex(fill, 1);
            grid.Children.Add(fill);
        }

        grid.Children.Add(edge);

        var visuals = new RevealVisuals(grid, edge, edgeBrush, fill, fillBrush);
        host.SetValue(VisualsProperty, visuals);
        return visuals;
    }

    private static void DetachVisuals(Border host)
    {
        if (host.GetValue(VisualsProperty) is not RevealVisuals v) return;

        v.Generation++;
        v.Edge.BeginAnimation(UIElement.OpacityProperty, null);
        v.Grid.Children.Remove(v.Edge);
        if (v.Fill != null)
        {
            v.Fill.BeginAnimation(UIElement.OpacityProperty, null);
            v.Grid.Children.Remove(v.Fill);
        }
        host.ClearValue(VisualsProperty);
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (TileControl.IsRevealSuppressed) return;
        if (sender is not Border host) return;

        var settings = SettingsService.Instance.Current;
        if (GetOrCreateVisuals(host, settings.EnableTileHoverGlow) is not { } v) return;

        v.Generation++;

        var (primary, secondary) = TileControl.ResolveEdgeHighlightColors(
            settings.EdgeHighlightStyle,
            SystemAccentColorService.CurrentAccentColor);
        v.EdgeBrush.GradientStops[0].Color = primary;
        v.EdgeBrush.GradientStops[1].Color = secondary;

        Point pos = e.GetPosition(v.Grid);
        v.LastPos = pos;
        v.EdgeBrush.Center = pos;
        v.EdgeBrush.GradientOrigin = pos;
        AnimateOpacity(v.Edge, 1.0, MotionTokens.DurationFast);

        if (v.Fill != null && v.FillBrush != null)
        {
            if (settings.EnableTileHoverGlow)
            {
                v.FillBrush.Center = pos;
                v.FillBrush.GradientOrigin = pos;
                AnimateOpacity(v.Fill, 1.0, MotionTokens.DurationFast);
            }
            else
            {
                v.Fill.BeginAnimation(UIElement.OpacityProperty, null);
                v.Fill.Opacity = 0;
            }
        }
    }

    private static void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Border host || host.GetValue(VisualsProperty) is not RevealVisuals v) return;

        Point pos = e.GetPosition(v.Grid);
        double dx = pos.X - v.LastPos.X;
        double dy = pos.Y - v.LastPos.Y;
        if ((dx * dx + dy * dy) < 9.0) return;

        v.LastPos = pos;
        v.EdgeBrush.Center = pos;
        v.EdgeBrush.GradientOrigin = pos;
        if (v.FillBrush != null && v.Fill?.Opacity > 0)
        {
            v.FillBrush.Center = pos;
            v.FillBrush.GradientOrigin = pos;
        }
    }

    private static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Border host || host.GetValue(VisualsProperty) is not RevealVisuals v) return;

        int gen = ++v.Generation;
        var duration = MotionTokens.DurationNormal;

        if (duration == TimeSpan.Zero)
        {
            DetachVisuals(host);
            return;
        }

        if (v.Fill != null && v.Fill.Opacity > 0)
        {
            AnimateOpacity(v.Fill, 0.0, duration);
        }

        var fadeOut = new DoubleAnimation(0.0, duration) { EasingFunction = SharedEase };
        fadeOut.Completed += (_, _) =>
        {
            if (!host.IsMouseOver && v.Generation == gen)
            {
                DetachVisuals(host);
            }
        };
        v.Edge.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private static void AnimateOpacity(UIElement target, double to, TimeSpan duration)
    {
        if (duration == TimeSpan.Zero)
        {
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = to;
            return;
        }

        target.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(to, duration) { EasingFunction = SharedEase },
            HandoffBehavior.SnapshotAndReplace);
    }
}
