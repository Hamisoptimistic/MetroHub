using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Dialogs;

namespace MetroHub;

public sealed partial class MainWindow
{
    private const double MediaOverlayHiddenOffsetY = 44;

    private DispatcherTimer? _mediaOverlayIntentTimer;
    private DispatcherTimer? _mediaOverlayGraceTimer;
    private TranslateTransform? MediaOverlayTranslate => MediaControlOverlayPill?.RenderTransform as TranslateTransform;
    private int _mediaOverlayAnimVersion;
    private bool _isMediaOverlayTargetVisible;
    private BitmapCache? _mediaOverlayBitmapCache;

    private bool IsMediaOverlayEnabled() =>
        Settings.ShowMediaControlOverlay && BackdropManager.IsOnlineVideoBackdrop(Settings.BackdropType);

    private void EnableMediaOverlayAnimationCache()
    {
        if (MediaControlOverlayPill == null) return;

        _mediaOverlayBitmapCache ??= new BitmapCache
        {
            RenderAtScale = 1.0,
            EnableClearType = false,
            SnapsToDevicePixels = false
        };

        _mediaOverlayBitmapCache.SnapsToDevicePixels = false;
        MediaControlOverlayPill.SnapsToDevicePixels = false;

        if (MediaControlOverlayPill.CacheMode != _mediaOverlayBitmapCache)
        {
            MediaControlOverlayPill.CacheMode = _mediaOverlayBitmapCache;
        }
    }

    private void DisableMediaOverlayAnimationCache(int capturedVersion)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (capturedVersion == _mediaOverlayAnimVersion && MediaControlOverlayPill != null)
            {
                MediaControlOverlayPill.CacheMode = null;
                MediaControlOverlayPill.SnapsToDevicePixels = true;
                if (_mediaOverlayBitmapCache != null)
                {
                    _mediaOverlayBitmapCache.SnapsToDevicePixels = true;
                }
            }
        }, DispatcherPriority.Background).FireAndForget("MainWindow.MediaOverlay.DisableAnimationCache");
    }

    private void SetupMediaOverlayTimers()
    {
        _mediaOverlayIntentTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _mediaOverlayIntentTimer.Tick += OnMediaOverlayIntentTimerTick;

        _mediaOverlayGraceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _mediaOverlayGraceTimer.Tick += OnMediaOverlayGraceTimerTick;

        SettingsService.Instance.SettingChanged -= OnMediaOverlaySettingChanged;
        SettingsService.Instance.SettingChanged += OnMediaOverlaySettingChanged;
    }

    private void StopMediaOverlayTimers()
    {
        SettingsService.Instance.SettingChanged -= OnMediaOverlaySettingChanged;

        if (_mediaOverlayIntentTimer != null)
        {
            _mediaOverlayIntentTimer.Stop();
            _mediaOverlayIntentTimer.Tick -= OnMediaOverlayIntentTimerTick;
            _mediaOverlayIntentTimer = null;
        }

        if (_mediaOverlayGraceTimer != null)
        {
            _mediaOverlayGraceTimer.Stop();
            _mediaOverlayGraceTimer.Tick -= OnMediaOverlayGraceTimerTick;
            _mediaOverlayGraceTimer = null;
        }
    }

    private void OnMediaOverlaySettingChanged(string propertyName)
    {
        if (propertyName is nameof(AppSettings.BackdropType) or nameof(AppSettings.ShowMediaControlOverlay))
        {
            Dispatcher.InvokeAsync(SyncMediaOverlayAvailability).FireAndForget("MainWindow.MediaOverlay.OnSettingChanged");
        }
    }

    private void SyncMediaOverlayAvailability()
    {
        bool enabled = IsMediaOverlayEnabled();
        if (BottomMediaEdgeHoverStrip != null)
        {
            BottomMediaEdgeHoverStrip.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!enabled)
        {
            HideMediaControlOverlayPill(immediate: true);
        }
    }

    private void OnBottomMediaEdgeHoverStripMouseEnter(object sender, MouseEventArgs e)
    {
        if (!IsMediaOverlayEnabled()) return;
        _mediaOverlayGraceTimer?.Stop();
        _mediaOverlayIntentTimer?.Stop();
        _mediaOverlayIntentTimer?.Start();
    }

    private void OnBottomMediaEdgeHoverStripMouseLeave(object sender, MouseEventArgs e)
    {
        if (MediaControlOverlayPill == null || MediaControlOverlayPill.Visibility != Visibility.Visible)
        {
            _mediaOverlayIntentTimer?.Stop();
            return;
        }

        if (IsDialogOpen) return;
        _mediaOverlayGraceTimer?.Stop();
        _mediaOverlayGraceTimer?.Start();
    }

    private void OnMediaOverlayIntentTimerTick(object? sender, EventArgs e)
    {
        _mediaOverlayIntentTimer?.Stop();
        if (!IsMediaOverlayEnabled()) return;

        if ((BottomMediaEdgeHoverStrip != null && BottomMediaEdgeHoverStrip.IsMouseOver) ||
            (MediaControlOverlayPill != null && MediaControlOverlayPill.IsMouseOver))
        {
            ShowMediaControlOverlayPill();
        }
    }

    private void OnMediaControlOverlayPillMouseEnter(object sender, MouseEventArgs e)
    {
        if (!IsMediaOverlayEnabled()) return;
        _mediaOverlayGraceTimer?.Stop();
        _mediaOverlayIntentTimer?.Stop();
        if (!_isMediaOverlayTargetVisible)
        {
            ShowMediaControlOverlayPill();
        }
    }

    private void OnMediaControlOverlayPillMouseLeave(object sender, MouseEventArgs e)
    {
        if (IsDialogOpen) return;
        _mediaOverlayGraceTimer?.Stop();
        _mediaOverlayGraceTimer?.Start();
    }

    private void OnMediaOverlayGraceTimerTick(object? sender, EventArgs e)
    {
        _mediaOverlayGraceTimer?.Stop();

        if (!IsMediaOverlayEnabled())
        {
            HideMediaControlOverlayPill(immediate: true);
            return;
        }

        if (IsDialogOpen) return;
        if (MediaControlOverlayPill != null && MediaControlOverlayPill.IsMouseOver) return;
        if (BottomMediaEdgeHoverStrip != null && BottomMediaEdgeHoverStrip.IsMouseOver) return;

        HideMediaControlOverlayPill();
    }

    private void OnMediaControlOverlayPillClick(object sender, RoutedEventArgs e)
    {
        if (!IsMediaOverlayEnabled()) return;
        HideMediaControlOverlayPill(immediate: true);
        OnlineVideoDialog.Show(this);
    }

    private void OnMediaOverlayMuteClick(object sender, RoutedEventArgs e)
    {
        if (!IsMediaOverlayEnabled()) return;
        bool isMuted = BackdropManager.ToggleOnlineVideoMute();
        SyncMediaOverlayMuteIcon(isMuted);
    }

    private void SyncMediaOverlayMuteIcon(bool isMuted)
    {
        if (MediaOverlayMuteIcon != null)
        {
            MediaOverlayMuteIcon.Symbol = isMuted
                ? Wpf.Ui.Controls.SymbolRegular.SpeakerOff24
                : Wpf.Ui.Controls.SymbolRegular.Speaker224;
        }
        if (MediaOverlayMuteButton != null)
        {
            System.Windows.Automation.AutomationProperties.SetName(
                MediaOverlayMuteButton,
                isMuted ? "Unmute Online Video" : "Mute Online Video");
        }
    }

    public void ShowMediaControlOverlayPill()
    {
        if (!IsMediaOverlayEnabled() || MediaControlOverlayPill == null || MediaOverlayTranslate == null) return;
        SyncMediaOverlayMuteIcon(_backdropManager?.IsOnlineVideoMuted ?? false);

        _mediaOverlayGraceTimer?.Stop();
        if (_isMediaOverlayTargetVisible &&
            MediaControlOverlayPill.Visibility == Visibility.Visible &&
            MediaOverlayTranslate.HasAnimatedProperties)
        {
            return;
        }

        _isMediaOverlayTargetVisible = true;

        if (MediaControlOverlayPill.Visibility == Visibility.Visible &&
            Math.Abs(MediaOverlayTranslate.Y) < 0.1 &&
            Math.Abs(MediaControlOverlayPill.Opacity - 1.0) < 0.01 &&
            !MediaOverlayTranslate.HasAnimatedProperties)
        {
            MediaControlOverlayPill.CacheMode = null;
            MediaControlOverlayPill.SnapsToDevicePixels = true;
            if (_mediaOverlayBitmapCache != null)
            {
                _mediaOverlayBitmapCache.SnapsToDevicePixels = true;
            }
            return;
        }

        MediaControlOverlayPill.Visibility = Visibility.Visible;
        EnableMediaOverlayAnimationCache();
        int capturedVersion = ++_mediaOverlayAnimVersion;

        double startY = MediaOverlayTranslate.Y;
        double startOpacity = MediaControlOverlayPill.Opacity;
        MediaOverlayTranslate.Y = 0;
        MediaControlOverlayPill.Opacity = 1.0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(180);

        var translateAnim = new DoubleAnimation
        {
            From = startY,
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        var opacityAnim = new DoubleAnimation
        {
            From = startOpacity,
            To = 1.0,
            Duration = duration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        translateAnim.Completed += (_, _) => DisableMediaOverlayAnimationCache(capturedVersion);

        MediaOverlayTranslate.BeginAnimation(TranslateTransform.YProperty, translateAnim);
        MediaControlOverlayPill.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
    }

    public void HideMediaControlOverlayPill(bool immediate = false)
    {
        if (MediaControlOverlayPill == null || MediaOverlayTranslate == null) return;

        _isMediaOverlayTargetVisible = false;

        if (immediate)
        {
            _mediaOverlayIntentTimer?.Stop();
            _mediaOverlayGraceTimer?.Stop();
            _mediaOverlayAnimVersion++;
            MediaControlOverlayPill.CacheMode = null;
            MediaControlOverlayPill.SnapsToDevicePixels = true;
            if (_mediaOverlayBitmapCache != null)
            {
                _mediaOverlayBitmapCache.SnapsToDevicePixels = true;
            }
            MediaOverlayTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            MediaControlOverlayPill.BeginAnimation(UIElement.OpacityProperty, null);
            MediaOverlayTranslate.Y = MediaOverlayHiddenOffsetY;
            MediaControlOverlayPill.Opacity = 0;
            MediaControlOverlayPill.Visibility = Visibility.Collapsed;
            return;
        }

        if (MediaControlOverlayPill.Visibility != Visibility.Visible)
        {
            MediaControlOverlayPill.CacheMode = null;
            MediaControlOverlayPill.SnapsToDevicePixels = true;
            if (_mediaOverlayBitmapCache != null)
            {
                _mediaOverlayBitmapCache.SnapsToDevicePixels = true;
            }
            MediaOverlayTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            MediaControlOverlayPill.BeginAnimation(UIElement.OpacityProperty, null);
            MediaOverlayTranslate.Y = MediaOverlayHiddenOffsetY;
            MediaControlOverlayPill.Opacity = 0;
            return;
        }

        EnableMediaOverlayAnimationCache();
        int capturedVersion = ++_mediaOverlayAnimVersion;

        double startY = MediaOverlayTranslate.Y;
        double startOpacity = MediaControlOverlayPill.Opacity;
        MediaOverlayTranslate.Y = MediaOverlayHiddenOffsetY;
        MediaControlOverlayPill.Opacity = 0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(200);

        var translateAnim = new DoubleAnimation
        {
            From = startY,
            To = MediaOverlayHiddenOffsetY,
            Duration = duration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        var opacityAnim = new DoubleAnimation
        {
            From = startOpacity,
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        translateAnim.Completed += (_, _) =>
        {
            if (capturedVersion == _mediaOverlayAnimVersion && !_isMediaOverlayTargetVisible && MediaControlOverlayPill != null)
            {
                MediaControlOverlayPill.Visibility = Visibility.Collapsed;
            }
            DisableMediaOverlayAnimationCache(capturedVersion);
        };

        MediaOverlayTranslate.BeginAnimation(TranslateTransform.YProperty, translateAnim);
        MediaControlOverlayPill.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
    }
}
