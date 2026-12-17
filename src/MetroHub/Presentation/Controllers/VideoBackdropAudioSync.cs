using System;
using System.Threading;
using System.Windows.Threading;
using MetroHub.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace MetroHub.Presentation.Controllers;

internal readonly record struct DriftCorrection(double PlaybackRate, bool ShouldSeek, bool UpdateCooldown);

/// <summary>
/// Coordinates companion audio playback for split-stream online video wallpapers
/// (where video and audio arrive as separate DASH streams).
/// </summary>
internal sealed class VideoBackdropAudioSync : IDisposable
{
    private const double DriftDeadzoneMs = 100.0;
    private const double DriftHardSeekMs = 500.0;
    private const double DriftNudgeFastRate = 1.03;
    private const double DriftNudgeSlowRate = 0.97;
    private static readonly TimeSpan DriftCorrectionCooldown = TimeSpan.FromSeconds(4);

    private readonly Dispatcher _dispatcher;
    private readonly Action<string, string>? _onAudioFailed;

    private MediaPlayer? _audioPlayer;
    private MediaSource? _currentAudioSource;
    private string? _audioUrl;
    private string? _loadedAudioUrl;
    private bool _isLive;
    private bool _isMuted;
    private double _volume = 1.0;
    private bool _isVideoPaused;
    private bool _isVideoBuffering;
    private bool _isQualitySwapHold;
    private bool _isAudioOpening;
    private bool _isAudioBuffering;
    private bool _isAudioOpened;
    private bool _pendingSeekToVideoPosition;
    private bool _hasRetriedCurrentAudioUrl;
    private bool _isHoldingVideo;
    private bool _isDisposed;
    private int _generation;
    private TimeSpan _livePosOffset;
    private DateTime _lastDriftCorrectionUtc = DateTime.MinValue;

    private Func<(TimeSpan Position, bool CanSeek)>? _getVideoPosition;
    private Func<bool>? _isVideoBusy;
    private Action<bool>? _setVideoHold;

    public VideoBackdropAudioSync(Dispatcher dispatcher, Action<string, string>? onAudioFailed = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _onAudioFailed = onAudioFailed;
    }

    public bool HasSource => _audioUrl != null;
    public bool IsHoldingVideo => _isHoldingVideo;

    public void Configure(
        string? audioUrl,
        bool isLive,
        bool isMuted,
        bool isVideoPaused,
        Func<(TimeSpan Position, bool CanSeek)> getVideoPosition,
        Func<bool> isVideoBusy,
        Action<bool> setVideoHold)
    {
        if (_isDisposed) return;

        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            Stop();
            return;
        }

        string trimmedUrl = audioUrl.Trim();
        bool sameTarget = string.Equals(_audioUrl, trimmedUrl, StringComparison.OrdinalIgnoreCase) &&
                          ReferenceEquals(_setVideoHold, setVideoHold);

        _isLive = isLive;
        _isVideoPaused = isVideoPaused;
        _isVideoBuffering = false;
        _getVideoPosition = getVideoPosition;
        _isVideoBusy = isVideoBusy;
        _setVideoHold = setVideoHold;

        if (sameTarget)
        {
            SetMuted(isMuted);
            SyncPlaybackState();
            return;
        }

        ReleaseSource();
        _audioUrl = trimmedUrl;
        _isMuted = isMuted;
        _isQualitySwapHold = false;
        _hasRetriedCurrentAudioUrl = false;
        _pendingSeekToVideoPosition = false;
        _livePosOffset = TimeSpan.Zero;
        _lastDriftCorrectionUtc = DateTime.MinValue;

        if (_isMuted)
        {
            SetVideoHold(false);
            return;
        }

        OpenCurrentAudioUrl();
    }

    public void SetMuted(bool isMuted)
    {
        if (_isDisposed || _isMuted == isMuted) return;

        _isMuted = isMuted;
        if (_audioUrl == null) return;

        if (_isMuted)
        {
            Interlocked.Increment(ref _generation);
            ResetAudioState();
            VideoWallpaperLog.Info("AudioSync", "Muted", "companion audio released");
            return;
        }

        _pendingSeekToVideoPosition = true;
        OpenCurrentAudioUrl();
    }

    public void SetVolume(double volume)
    {
        if (_isDisposed) return;
        _volume = Math.Clamp(volume, 0.0, 1.0);
        if (_audioPlayer != null && !_isMuted)
        {
            _audioPlayer.Volume = _volume;
        }
    }

    public void NotifyVideoSeeked(TimeSpan position)
    {
        if (_isDisposed || _audioUrl == null || _isMuted || _isLive || _audioPlayer == null || !_isAudioOpened)
        {
            return;
        }

        ResetPlaybackRate();
        _lastDriftCorrectionUtc = DateTime.MinValue;
        if (_audioPlayer.PlaybackSession.CanSeek)
        {
            TimeSpan clamped = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            Safe.TryIgnore(() => _audioPlayer.PlaybackSession.Position = clamped, "VideoBackdropAudioSync.Seek");
        }

        SyncPlaybackState();
    }

    public void SetVideoPaused(bool isPaused)
    {
        if (_isDisposed || _isVideoPaused == isPaused) return;
        _isVideoPaused = isPaused;
        SyncPlaybackState();
    }

    public void SetQualitySwapHold(bool hold)
    {
        if (_isDisposed || _isQualitySwapHold == hold) return;
        _isQualitySwapHold = hold;
        SyncPlaybackState();
    }

    public void NotifyVideoOpened()
    {
        if (_isDisposed || _audioUrl == null) return;
        SyncPlaybackState();
    }

    public void NotifyVideoBuffering(bool isBuffering)
    {
        if (_isDisposed || _isVideoBuffering == isBuffering) return;
        _isVideoBuffering = isBuffering;
        SyncPlaybackState();
    }

    public void NotifyVideoLooped(TimeSpan position)
    {
        if (_isDisposed || _audioUrl == null || _isMuted || _audioPlayer == null || !_isAudioOpened)
        {
            return;
        }

        ResetPlaybackRate();
        _lastDriftCorrectionUtc = DateTime.MinValue;
        if (!_isLive && _audioPlayer.PlaybackSession.CanSeek)
        {
            Safe.TryIgnore(() => _audioPlayer.PlaybackSession.Position = position, "VideoBackdropAudioSync.LoopSeek");
        }

        SyncPlaybackState();
    }

    internal static DriftCorrection EvaluateDrift(
        TimeSpan videoPos,
        TimeSpan audioPos,
        DateTime utcNow,
        DateTime lastCorrectionUtc,
        double currentRate,
        bool allowSeek = true)
    {
        double driftMs = (videoPos - audioPos).TotalMilliseconds;
        double absDriftMs = Math.Abs(driftMs);
        if (absDriftMs < DriftDeadzoneMs)
        {
            return new DriftCorrection(1.0, ShouldSeek: false, UpdateCooldown: false);
        }

        bool cooldownElapsed = lastCorrectionUtc == DateTime.MinValue ||
                               (utcNow - lastCorrectionUtc) >= DriftCorrectionCooldown;

        if (allowSeek && absDriftMs > DriftHardSeekMs)
        {
            return cooldownElapsed
                ? new DriftCorrection(1.0, ShouldSeek: true, UpdateCooldown: true)
                : new DriftCorrection(1.0, ShouldSeek: false, UpdateCooldown: false);
        }

        double desiredRate = driftMs > 0 ? DriftNudgeFastRate : DriftNudgeSlowRate;
        bool sameDirectionNudge = (desiredRate > 1.0 && currentRate > 1.01) ||
                                  (desiredRate < 1.0 && currentRate < 0.99);
        if (sameDirectionNudge)
        {
            return new DriftCorrection(desiredRate, ShouldSeek: false, UpdateCooldown: false);
        }

        return cooldownElapsed
            ? new DriftCorrection(desiredRate, ShouldSeek: false, UpdateCooldown: true)
            : new DriftCorrection(1.0, ShouldSeek: false, UpdateCooldown: false);
    }

    public void TickDriftSync(DateTime utcNow)
    {
        if (_isDisposed ||
            _audioUrl == null ||
            _isMuted ||
            !_isAudioOpened ||
            _isAudioOpening ||
            _isAudioBuffering ||
            _isVideoPaused ||
            _isVideoBuffering ||
            _isQualitySwapHold ||
            (_isVideoBusy?.Invoke() ?? false) ||
            _audioPlayer == null ||
            _getVideoPosition == null)
        {
            return;
        }

        MediaPlaybackSession session = _audioPlayer.PlaybackSession;
        if (session.PlaybackState != MediaPlaybackState.Playing)
        {
            return;
        }

        (TimeSpan videoPos, bool videoCanSeek) = _getVideoPosition();
        if (videoPos < TimeSpan.Zero)
        {
            return;
        }

        TimeSpan audioPos = session.Position;
        TimeSpan alignedVideoPos = _isLive ? (videoPos - _livePosOffset) : videoPos;
        bool allowSeek = !_isLive && videoCanSeek && session.CanSeek;
        double currentRate = session.PlaybackRate;
        DriftCorrection correction = EvaluateDrift(alignedVideoPos, audioPos, utcNow, _lastDriftCorrectionUtc, currentRate, allowSeek);

        if (correction.ShouldSeek)
        {
            ResetPlaybackRate();
            if (allowSeek)
            {
                Safe.TryIgnore(() => session.Position = alignedVideoPos, "VideoBackdropAudioSync.DriftSeek");
                if (correction.UpdateCooldown)
                {
                    _lastDriftCorrectionUtc = utcNow;
                }
                double driftMs = (alignedVideoPos - audioPos).TotalMilliseconds;
                if (Math.Abs(driftMs) >= 500.0)
                {
                    VideoWallpaperLog.Info("AudioSync", "DriftSeek", $"drift={driftMs:0}ms, pos={alignedVideoPos:mm\\:ss\\.fff}");
                }
            }
            return;
        }

        if (Math.Abs(currentRate - correction.PlaybackRate) > 0.001)
        {
            Safe.TryIgnore(() => session.PlaybackRate = correction.PlaybackRate, "VideoBackdropAudioSync.DriftRate");
            if (correction.UpdateCooldown)
            {
                _lastDriftCorrectionUtc = utcNow;
            }
        }
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        _isVideoPaused = false;
        _isVideoBuffering = false;
        _isQualitySwapHold = false;
        _hasRetriedCurrentAudioUrl = false;
        ResetAudioState(clearUrl: true);
        _getVideoPosition = null;
        _isVideoBusy = null;
        _setVideoHold = null;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        Stop();
        _isDisposed = true;

        if (_audioPlayer != null)
        {
            _audioPlayer.MediaOpened -= OnAudioMediaOpened;
            _audioPlayer.MediaFailed -= OnAudioMediaFailed;
            _audioPlayer.MediaEnded -= OnAudioMediaEnded;
            _audioPlayer.PlaybackSession.PlaybackStateChanged -= OnAudioPlaybackStateChanged;
            _audioPlayer.PlaybackSession.BufferingStarted -= OnAudioBufferingStarted;
            _audioPlayer.PlaybackSession.BufferingEnded -= OnAudioBufferingEnded;
            _audioPlayer.Dispose();
            _audioPlayer = null;
        }
    }

    private void EnsurePlayer()
    {
        if (_audioPlayer != null) return;

        _audioPlayer = new MediaPlayer
        {
            IsLoopingEnabled = false,
            IsMuted = false,
            Volume = _volume,
            AutoPlay = false
        };
        _audioPlayer.CommandManager.IsEnabled = false;
        _audioPlayer.MediaOpened += OnAudioMediaOpened;
        _audioPlayer.MediaFailed += OnAudioMediaFailed;
        _audioPlayer.MediaEnded += OnAudioMediaEnded;
        _audioPlayer.PlaybackSession.PlaybackStateChanged += OnAudioPlaybackStateChanged;
        _audioPlayer.PlaybackSession.BufferingStarted += OnAudioBufferingStarted;
        _audioPlayer.PlaybackSession.BufferingEnded += OnAudioBufferingEnded;
    }

    private void OpenCurrentAudioUrl()
    {
        if (_isDisposed || string.IsNullOrWhiteSpace(_audioUrl) || _isMuted) return;

        try
        {
            EnsurePlayer();
            int gen = Interlocked.Increment(ref _generation);
            _isAudioOpening = true;
            _isAudioBuffering = false;
            _isAudioOpened = false;

            SetVideoHold(true);

            var nextSource = MediaSource.CreateFromUri(new Uri(_audioUrl, UriKind.Absolute));
            MediaSource? previousSource = _currentAudioSource;
            string? previousUrl = _loadedAudioUrl;

            _currentAudioSource = nextSource;
            _loadedAudioUrl = _audioUrl;
            if (!string.Equals(previousUrl, _audioUrl, StringComparison.OrdinalIgnoreCase))
            {
                WinInetVideoCacheCleaner.Acquire(_audioUrl);
            }
            _audioPlayer!.IsMuted = false;
            _audioPlayer.Volume = _volume;
            _audioPlayer.Source = nextSource;

            previousSource?.Dispose();
            if (!string.Equals(previousUrl, _audioUrl, StringComparison.OrdinalIgnoreCase))
            {
                WinInetVideoCacheCleaner.ReleaseAndEvict(previousUrl);
            }
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Warn("AudioSync", "OpenFail", $"source={VideoWallpaperLog.SummarizeUrl(_audioUrl)}", ex);
            ResetAudioState();
        }
    }

    private void ResetAudioState(bool clearUrl = false)
    {
        if (clearUrl)
        {
            _audioUrl = null;
        }
        _pendingSeekToVideoPosition = false;
        _livePosOffset = TimeSpan.Zero;
        _isAudioOpening = false;
        _isAudioBuffering = false;
        _isAudioOpened = false;
        _lastDriftCorrectionUtc = DateTime.MinValue;
        ResetPlaybackRate();
        ReleaseSource();
        SetVideoHold(false);
    }

    private void SyncPlaybackState()
    {
        if (_isDisposed || _audioUrl == null || _isMuted)
        {
            SetVideoHold(false);
            PauseAudioPlayer();
            return;
        }

        bool audioBusy = _isAudioOpening || _isAudioBuffering;
        SetVideoHold(audioBusy);

        bool videoBusy = _isVideoBuffering || _isQualitySwapHold || (_isVideoBusy?.Invoke() ?? false);
        if (_isVideoPaused || videoBusy)
        {
            PauseAudioPlayer();
            return;
        }

        if (_isAudioOpened && _audioPlayer != null &&
            _audioPlayer.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            Safe.TryIgnore(() => _audioPlayer.Play(), "VideoBackdropAudioSync.Play");
        }
    }

    private void SetVideoHold(bool hold)
    {
        if (_isHoldingVideo == hold) return;
        _isHoldingVideo = hold;
        _setVideoHold?.Invoke(hold);
    }

    private void PauseAudioPlayer()
    {
        if (_audioPlayer == null) return;
        ResetPlaybackRate();
        if (_audioPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            Safe.TryIgnore(() => _audioPlayer.Pause(), "VideoBackdropAudioSync.Pause");
        }
    }

    private void ResetPlaybackRate()
    {
        if (_audioPlayer != null && Math.Abs(_audioPlayer.PlaybackSession.PlaybackRate - 1.0) > 0.001)
        {
            Safe.TryIgnore(() => _audioPlayer.PlaybackSession.PlaybackRate = 1.0, "VideoBackdropAudioSync.ResetRate");
        }
    }

    private void ReleaseSource()
    {
        string? urlToEvict = _loadedAudioUrl;
        _loadedAudioUrl = null;

        if (_audioPlayer != null)
        {
            Safe.TryIgnore(() => _audioPlayer.Pause(), "VideoBackdropAudioSync.ReleasePause");
            Safe.TryIgnore(() => _audioPlayer.Source = null, "VideoBackdropAudioSync.ReleaseSource");
        }

        if (_currentAudioSource != null)
        {
            Safe.TryIgnore(() => _currentAudioSource.Dispose(), "VideoBackdropAudioSync.DisposeSource");
            _currentAudioSource = null;
        }

        WinInetVideoCacheCleaner.ReleaseAndEvict(urlToEvict);
    }

    private void OnAudioMediaOpened(MediaPlayer sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation) || _audioUrl == null || _isMuted || _audioPlayer == null)
            {
                return;
            }

            _isAudioOpened = true;
            _isAudioOpening = false;
            _isAudioBuffering = sender.PlaybackSession.PlaybackState == MediaPlaybackState.Buffering;
            _hasRetriedCurrentAudioUrl = false;

            bool forceSeek = _pendingSeekToVideoPosition;
            _pendingSeekToVideoPosition = false;
            if (_isLive && _getVideoPosition != null)
            {
                (TimeSpan videoPos, _) = _getVideoPosition();
                TimeSpan audioPos = _audioPlayer.PlaybackSession.Position;
                _livePosOffset = videoPos >= TimeSpan.Zero ? videoPos - audioPos : TimeSpan.Zero;
            }
            else if (!_isLive && !_isQualitySwapHold && _getVideoPosition != null)
            {
                (TimeSpan videoPos, bool videoCanSeek) = _getVideoPosition();
                if (videoCanSeek && _audioPlayer.PlaybackSession.CanSeek && videoPos >= TimeSpan.Zero)
                {
                    TimeSpan audioPos = _audioPlayer.PlaybackSession.Position;
                    bool shouldSeek = (forceSeek && videoPos > TimeSpan.Zero) ||
                                      Math.Abs((videoPos - audioPos).TotalMilliseconds) > 150.0;
                    if (shouldSeek)
                    {
                        Safe.TryIgnore(
                            () => _audioPlayer.PlaybackSession.Position = videoPos,
                            forceSeek ? "VideoBackdropAudioSync.SeekOnUnmute" : "VideoBackdropAudioSync.InitialAlign");
                        _lastDriftCorrectionUtc = DateTime.UtcNow;
                    }
                }
            }

            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioMediaOpened");
    }

    private void OnAudioMediaEnded(MediaPlayer sender, object args) { }

    internal static string FormatMediaFailedMessage(MediaPlayerError error, string? errorMessage, Exception? extendedError)
    {
        string? detail = !string.IsNullOrWhiteSpace(errorMessage)
            ? errorMessage.Trim()
            : (!string.IsNullOrWhiteSpace(extendedError?.Message) ? extendedError.Message.Trim() : null);
        if (extendedError is not null)
        {
            return detail is not null
                ? $"{error} (hr=0x{extendedError.HResult:X8}): {detail}"
                : $"{error} (hr=0x{extendedError.HResult:X8})";
        }

        return $"{error}: {detail ?? "Audio failed"}";
    }

    private void OnAudioMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        int gen = Volatile.Read(ref _generation);
        string msg = FormatMediaFailedMessage(args.Error, args.ErrorMessage, args.ExtendedErrorCode);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation)) return;

            string failedUrl = _audioUrl ?? string.Empty;
            VideoWallpaperLog.Warn("AudioSync", "Failed", $"a{gen}  {msg}");

            if (!_hasRetriedCurrentAudioUrl && !_isMuted && !string.IsNullOrWhiteSpace(_audioUrl))
            {
                _hasRetriedCurrentAudioUrl = true;
                ResetAudioState(clearUrl: false);
                int retryGen = Volatile.Read(ref _generation);
                VideoWallpaperLog.Info("AudioSync", "Retry", $"a{gen} retrying cached audio once");
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(300).ConfigureAwait(false);
                    if (_isDisposed || retryGen != Volatile.Read(ref _generation)) return;
                    _dispatcher.InvokeAsync(() =>
                    {
                        if (_isDisposed || retryGen != Volatile.Read(ref _generation) || _isMuted || string.IsNullOrWhiteSpace(_audioUrl))
                        {
                            return;
                        }
                        _pendingSeekToVideoPosition = true;
                        OpenCurrentAudioUrl();
                    }).FireAndForget("VideoBackdropAudioSync.RetryCachedAudio");
                }).FireAndForget("VideoBackdropAudioSync.DelayRetryCachedAudio");
                return;
            }

            ResetAudioState(clearUrl: true);
            _onAudioFailed?.Invoke(failedUrl, msg);
        }).FireAndForget("VideoBackdropAudioSync.OnAudioMediaFailed");
    }

    private void OnAudioPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        MediaPlaybackState state = sender.PlaybackState;
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation) || _audioUrl == null || _isMuted) return;

            if (state == MediaPlaybackState.Buffering)
            {
                _isAudioBuffering = true;
            }
            else if (state is MediaPlaybackState.Playing or MediaPlaybackState.Paused)
            {
                _isAudioOpening = false;
                _isAudioBuffering = false;
            }

            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioPlaybackStateChanged");
    }

    private void OnAudioBufferingStarted(MediaPlaybackSession sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation) || _audioUrl == null || _isMuted) return;
            _isAudioBuffering = true;
            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioBufferingStarted");
    }

    private void OnAudioBufferingEnded(MediaPlaybackSession sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation) || _audioUrl == null || _isMuted) return;
            _isAudioBuffering = false;
            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioBufferingEnded");
    }
}
