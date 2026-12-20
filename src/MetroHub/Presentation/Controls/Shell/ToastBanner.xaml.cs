using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MetroHub.Core.Services;
using MetroHub.Presentation.Themes;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Lightweight, GPU-accelerated shell notification banner with zero software shadows.
/// </summary>
public partial class ToastBanner : UserControl
{
    private static readonly Duration OpenDuration = new(TimeSpan.FromMilliseconds(160));
    private static readonly Duration CloseDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly IEasingFunction OpenEase = CreateEase(EasingMode.EaseOut);
    private static readonly IEasingFunction CloseEase = CreateEase(EasingMode.EaseIn);

    private CancellationTokenSource? _dismissCts;
    private int _animGeneration;

    public ToastBanner()
    {
        InitializeComponent();
    }

    public void Show(string message, bool isError = false, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => Show(message, isError, title)).FireAndForget("ToastBanner.Show");
            return;
        }

        CancelDismissTimer();
        int gen = ++_animGeneration;

        if (isError)
        {
            IconText.Text = "\uE814";
            IconText.Foreground = ThemeTokens.StatusWarningBrush;
        }
        else
        {
            IconText.Text = "\uE946";
            IconText.SetResourceReference(TextBlock.ForegroundProperty, "SystemAccentColorPrimaryBrush");
        }

        string? effectiveTitle = string.IsNullOrWhiteSpace(title) ? (isError ? "Warning" : null) : title.Trim();
        bool hasTitle = !string.IsNullOrEmpty(effectiveTitle);
        TitleText.Text = effectiveTitle ?? string.Empty;
        TitleText.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
        MessageText.Text = message.Trim();
        MessageText.Margin = hasTitle ? new Thickness(0, 2, 0, 0) : new Thickness(0);

        Visibility = Visibility.Visible;
        Card.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = true };

        int fps = GetTargetFps();
        var fadeIn = CreateAnimation(Card.Opacity, 1.0, OpenDuration, OpenEase, fps);
        var slideIn = CreateAnimation(SlideTransform.Y, 0.0, OpenDuration, OpenEase, fps);
        fadeIn.Completed += (_, _) =>
        {
            if (gen != _animGeneration) return;
            Card.BeginAnimation(OpacityProperty, null);
            SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            Card.Opacity = 1.0;
            SlideTransform.Y = 0.0;
            Card.CacheMode = null;
        };

        Card.BeginAnimation(OpacityProperty, fadeIn);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);

        var cts = new CancellationTokenSource();
        _dismissCts = cts;
        AutoDismissAsync(gen, cts.Token).FireAndForget("ToastBanner.AutoDismiss");
    }

    public void Dismiss()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(Dismiss).FireAndForget("ToastBanner.Dismiss");
            return;
        }

        CancelDismissTimer();
        if (Visibility != Visibility.Visible)
        {
            return;
        }

        int gen = ++_animGeneration;
        Card.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = true };

        int fps = GetTargetFps();
        var fadeOut = CreateAnimation(Card.Opacity, 0.0, CloseDuration, CloseEase, fps);
        var slideOut = CreateAnimation(SlideTransform.Y, 14.0, CloseDuration, CloseEase, fps);
        fadeOut.Completed += (_, _) =>
        {
            if (gen != _animGeneration) return;
            Card.BeginAnimation(OpacityProperty, null);
            SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            Card.Opacity = 0.0;
            SlideTransform.Y = 18.0;
            Card.CacheMode = null;
            Visibility = Visibility.Collapsed;
        };

        Card.BeginAnimation(OpacityProperty, fadeOut);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    private async Task AutoDismissAsync(int gen, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DefaultTimeout, ct).ConfigureAwait(true);
            if (gen == _animGeneration)
            {
                Dismiss();
            }
        }
        catch (OperationCanceledException)
        {
            // Replaced or manually dismissed.
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void OnUnloaded(object sender, RoutedEventArgs e) => CancelDismissTimer();

    private void CancelDismissTimer()
    {
        if (_dismissCts is { } cts)
        {
            _dismissCts = null;
            cts.Cancel();
            cts.Dispose();
        }
    }

    private static int GetTargetFps()
    {
        int refreshRate = NativeMethods.GetScreenRefreshRate();
        return refreshRate > 0 ? refreshRate : 100;
    }

    private static DoubleAnimation CreateAnimation(
        double from,
        double to,
        Duration duration,
        IEasingFunction easing,
        int fps)
    {
        var anim = new DoubleAnimation(from, to, duration) { EasingFunction = easing };
        Timeline.SetDesiredFrameRate(anim, fps);
        return anim;
    }

    private static CubicEase CreateEase(EasingMode mode)
    {
        var ease = new CubicEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }
}
