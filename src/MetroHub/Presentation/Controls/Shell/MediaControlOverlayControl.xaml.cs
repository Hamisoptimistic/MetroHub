using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Pure media transport bar content hosted inside <see cref="MediaControlOverlayWindow"/>.
/// </summary>
public sealed partial class MediaControlOverlayControl : UserControl, IDisposable
{
    private BackdropManager? _backdropManager;
    private Func<AppSettings>? _settingsProvider;
    private Action? _openDialogAction;

    private bool _isActive;
    private bool _isLiveBadgeVisible;
    private bool _isHeartbeatSubscribed;
    private bool _isSeeking;
    private bool _isAdjustingVolume;
    private bool _isSyncingUi;
    private bool _isDisposed;
    private Storyboard? _liveWaveStoryboard;

    public event Action? InteractionCompleted;

    public bool IsInteracting => _isSeeking || _isAdjustingVolume;

    public MediaControlOverlayControl()
    {
        InitializeComponent();
    }

    public void Attach(
        BackdropManager backdropManager,
        Func<AppSettings> settingsProvider,
        Action openDialogAction)
    {
        ArgumentNullException.ThrowIfNull(backdropManager);
        ArgumentNullException.ThrowIfNull(settingsProvider);
        ArgumentNullException.ThrowIfNull(openDialogAction);

        Detach();
        _isDisposed = false;
        _backdropManager = backdropManager;
        _settingsProvider = settingsProvider;
        _openDialogAction = openDialogAction;
        _backdropManager.OnlineVideoStateChanged += OnBackdropVideoStateChanged;
        RefreshPlaybackState();
    }

    public void SetActive(bool active)
    {
        if (_isDisposed) return;

        _isActive = active;

        if (active)
        {
            RefreshPlaybackState();
            SyncHeartbeatSubscription(true);
        }
        else
        {
            _isSeeking = false;
            _isAdjustingVolume = false;
            SyncHeartbeatSubscription(false);
        }

        SyncLiveWaveAnimation();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Detach();
    }

    internal static string GetVolumeGlyph(bool isMuted, double volume)
    {
        if (isMuted) return "\uE74F";
        if (volume <= 0.001) return "\uE992";
        if (volume < 0.33) return "\uE993";
        if (volume < 0.66) return "\uE994";
        return "\uE995";
    }

    internal static string FormatTimestamp(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        return value.TotalHours >= 1.0
            ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private void Detach()
    {
        SetActive(false);

        if (_backdropManager != null)
        {
            _backdropManager.OnlineVideoStateChanged -= OnBackdropVideoStateChanged;
            _backdropManager = null;
        }

        _settingsProvider = null;
        _openDialogAction = null;
        InteractionCompleted = null;
    }

    private bool IsControlEnabled()
    {
        if (_isDisposed || _settingsProvider == null) return false;
        AppSettings settings = _settingsProvider();
        return settings.ShowMediaControlOverlay && BackdropManager.IsOnlineVideoBackdrop(settings.BackdropType);
    }

    private void SyncHeartbeatSubscription(bool active)
    {
        bool shouldSubscribe = active && !_isDisposed;
        if (shouldSubscribe == _isHeartbeatSubscribed) return;

        if (shouldSubscribe)
        {
            WidgetHeartbeatService.SecondTick += OnHeartbeatTick;
        }
        else
        {
            WidgetHeartbeatService.SecondTick -= OnHeartbeatTick;
        }

        _isHeartbeatSubscribed = shouldSubscribe;
    }

    private void OnHeartbeatTick(DateTime _) => RefreshPlaybackState();

    private void OnBackdropVideoStateChanged()
    {
        if (_isDisposed) return;
        Dispatcher.InvokeAsync(RefreshPlaybackState).FireAndForget("MediaControlOverlayControl.OnStateChanged");
    }

    private void RefreshPlaybackState()
    {
        if (_isDisposed || _backdropManager == null) return;

        OnlineVideoPlaybackState state = _backdropManager.GetOnlineVideoPlaybackState();

        _isSyncingUi = true;
        try
        {
            PrevButton.IsEnabled = state.CanGoPrevious;
            NextButton.IsEnabled = state.CanGoNext;
            PlayPauseButton.IsEnabled = state.IsActive;

            PlayPauseIcon.Text = state.IsPaused ? "\uE768" : "\uE769";
            AutomationProperties.SetName(PlayPauseButton, state.IsPaused ? "Play Video" : "Pause Video");

            bool showLive = state.IsLive || (state.IsActive && !state.CanSeek);
            _isLiveBadgeVisible = showLive;
            SeekbarPanel.Visibility = showLive ? Visibility.Collapsed : Visibility.Visible;
            LiveBadge.Visibility = showLive ? Visibility.Visible : Visibility.Collapsed;
            SyncLiveWaveAnimation();

            if (!showLive && !_isSeeking)
            {
                double maxSeconds = state.Duration.TotalSeconds > 0 ? state.Duration.TotalSeconds : 1.0;
                SeekSlider.IsEnabled = state.CanSeek && state.Duration > TimeSpan.Zero;
                SeekSlider.Maximum = maxSeconds;
                SeekSlider.Value = Math.Clamp(state.Position.TotalSeconds, 0.0, maxSeconds);
                PositionText.Text = FormatTimestamp(state.Position);
                DurationText.Text = FormatTimestamp(state.Duration);
            }

            MuteIcon.Text = GetVolumeGlyph(state.IsMuted, state.Volume);
            AutomationProperties.SetName(MuteButton, state.IsMuted ? "Unmute Online Video" : "Mute Online Video");

            if (!_isAdjustingVolume)
            {
                VolumeSlider.IsMuted = state.IsMuted;
                VolumeSlider.Value = Math.Round(state.Volume * 100.0);
            }
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    private void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _backdropManager?.StepOnlineVideo(-1);
        }
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _backdropManager?.ToggleOnlineVideoPlayPause();
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _backdropManager?.StepOnlineVideo(1);
        }
    }

    private void OnSeekDragStarted(object? sender, EventArgs e) => _isSeeking = true;

    private void OnSeekDragCompleted(object? sender, EventArgs e)
    {
        _isSeeking = false;
        CommitSeek(SeekSlider.Value);
        InteractionCompleted?.Invoke();
    }

    private void OnSeekValueChanged(object? sender, double newValue)
    {
        if (_isSyncingUi) return;

        PositionText.Text = FormatTimestamp(TimeSpan.FromSeconds(Math.Max(0.0, newValue)));
        if (!_isSeeking)
        {
            CommitSeek(newValue);
        }
    }

    private void CommitSeek(double seconds)
    {
        if (!IsControlEnabled()) return;
        _backdropManager?.SeekOnlineVideo(TimeSpan.FromSeconds(Math.Max(0.0, seconds)));
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _backdropManager?.ToggleOnlineVideoMute();
        }
    }

    private void OnVolumeDragStarted(object? sender, EventArgs e) => _isAdjustingVolume = true;

    private void OnVolumeDragCompleted(object? sender, EventArgs e)
    {
        _isAdjustingVolume = false;
        if (IsControlEnabled())
        {
            _backdropManager?.SetOnlineVideoVolume(VolumeSlider.Value / 100.0, persist: true);
        }
        InteractionCompleted?.Invoke();
    }

    private void OnVolumeValueChanged(object? sender, double newValue)
    {
        if (_isSyncingUi || !IsControlEnabled()) return;
        _backdropManager?.SetOnlineVideoVolume(newValue / 100.0, persist: !_isAdjustingVolume);
    }

    private void OnOpenDialogClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _openDialogAction?.Invoke();
        }
    }

    private void SyncLiveWaveAnimation()
    {
        bool shouldRun = _isActive && _isLiveBadgeVisible && !_isDisposed;
        if (shouldRun)
        {
            if (_liveWaveStoryboard != null) return;
            _liveWaveStoryboard = BuildLiveWaveStoryboard();
            _liveWaveStoryboard.Begin(this, isControllable: true);
        }
        else
        {
            if (_liveWaveStoryboard == null) return;
            _liveWaveStoryboard.Stop(this);
            _liveWaveStoryboard.Remove(this);
            _liveWaveStoryboard = null;
        }
    }

    private Storyboard BuildLiveWaveStoryboard()
    {
        var storyboard = new Storyboard();
        int refreshRate = NativeMethods.GetScreenRefreshRate();
        Timeline.SetDesiredFrameRate(storyboard, refreshRate > 0 ? refreshRate : 60);

        var waveEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        waveEase.Freeze();

        var dotEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
        dotEase.Freeze();

        TimeSpan cycle = TimeSpan.FromMilliseconds(2100);
        AddBreathingScale(storyboard, LiveDot, cycle, dotEase);
        AddBroadcastWave(storyboard, LiveWave1, TimeSpan.Zero, cycle, waveEase);
        AddBroadcastWave(storyboard, LiveWave2, TimeSpan.FromMilliseconds(420), cycle, waveEase);

        return storyboard;
    }

    private static void AddBreathingScale(Storyboard storyboard, UIElement target, TimeSpan cycle, IEasingFunction ease)
    {
        TimeSpan peakTime = TimeSpan.FromMilliseconds(735);
        foreach (string path in new[]
        {
            "(UIElement.RenderTransform).(ScaleTransform.ScaleX)",
            "(UIElement.RenderTransform).(ScaleTransform.ScaleY)"
        })
        {
            var anim = new DoubleAnimationUsingKeyFrames
            {
                Duration = cycle,
                RepeatBehavior = RepeatBehavior.Forever
            };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(peakTime), ease));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(cycle), ease));

            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath(path));
            storyboard.Children.Add(anim);
        }
    }

    private static void AddBroadcastWave(
        Storyboard storyboard,
        UIElement wave,
        TimeSpan beginTime,
        TimeSpan cycle,
        IEasingFunction ease)
    {
        foreach (string path in new[]
        {
            "(UIElement.RenderTransform).(ScaleTransform.ScaleX)",
            "(UIElement.RenderTransform).(ScaleTransform.ScaleY)"
        })
        {
            var scaleAnim = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = beginTime,
                Duration = cycle,
                RepeatBehavior = RepeatBehavior.Forever
            };
            scaleAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.78, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            scaleAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.48, KeyTime.FromTimeSpan(cycle), ease));

            Storyboard.SetTarget(scaleAnim, wave);
            Storyboard.SetTargetProperty(scaleAnim, new PropertyPath(path));
            storyboard.Children.Add(scaleAnim);
        }

        var opacityAnim = new DoubleAnimationUsingKeyFrames
        {
            BeginTime = beginTime,
            Duration = cycle,
            RepeatBehavior = RepeatBehavior.Forever
        };
        opacityAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        opacityAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(462))));
        opacityAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(cycle), ease));

        Storyboard.SetTarget(opacityAnim, wave);
        Storyboard.SetTargetProperty(opacityAnim, new PropertyPath(UIElement.OpacityProperty));
        storyboard.Children.Add(opacityAnim);
    }
}
