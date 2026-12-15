using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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

    private bool _isHeartbeatSubscribed;
    private bool _isSeeking;
    private bool _isAdjustingVolume;
    private bool _isSyncingUi;
    private bool _isDisposed;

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
            SeekbarPanel.Visibility = showLive ? Visibility.Collapsed : Visibility.Visible;
            LiveBadge.Visibility = showLive ? Visibility.Visible : Visibility.Collapsed;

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
}
