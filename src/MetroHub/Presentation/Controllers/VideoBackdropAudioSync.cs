using System;
using System.Threading;
using System.Windows.Threading;
using MetroHub.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace MetroHub.Presentation.Controllers;

/// <summary>
/// Coordinates companion audio playback for split-stream online video wallpapers
/// (where video and audio arrive as separate DASH streams).
/// </summary>
internal sealed class VideoBackdropAudioSync : IDisposable
{
    private readonly Dispatcher _dispatcher;

    private MediaPlayer? _audioPlayer;
    private MediaSource? _currentAudioSource;
    private string? _audioUrl;
    private string? _loadedAudioUrl;
    private bool _isLive;
    private bool _isMuted;
    private bool _isVideoPaused;
    private bool _isVideoBuffering;
    private bool _isAudioOpening;
    private bool _isAudioBuffering;
    private bool _isAudioOpened;
    private bool _pendingSeekToVideoPosition;
    private bool _isHoldingVideo;
    private bool _isDisposed;
    private int _generation;

    private Func<(TimeSpan Position, bool CanSeek)>? _getVideoPosition;
    private Func<bool>? _isVideoBusy;
    private Action<bool>? _setVideoHold;

    public VideoBackdropAudioSync(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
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
        _pendingSeekToVideoPosition = false;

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
            _pendingSeekToVideoPosition = false;
            _isAudioOpening = false;
            _isAudioBuffering = false;
            _isAudioOpened = false;
            ReleaseSource();
            SetVideoHold(false);
            VideoWallpaperLog.Info("AudioSync", "Muted", "companion audio released");
            return;
        }

        _pendingSeekToVideoPosition = true;
        OpenCurrentAudioUrl();
    }

    public void SetVideoPaused(bool isPaused)
    {
        if (_isDisposed || _isVideoPaused == isPaused) return;
        _isVideoPaused = isPaused;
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

        if (!_isLive && _audioPlayer.PlaybackSession.CanSeek)
        {
            Safe.TryIgnore(() => _audioPlayer.PlaybackSession.Position = position, "VideoBackdropAudioSync.LoopSeek");
        }

        SyncPlaybackState();
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        _audioUrl = null;
        _pendingSeekToVideoPosition = false;
        _isAudioOpening = false;
        _isAudioBuffering = false;
        _isAudioOpened = false;
        _isVideoPaused = false;
        _isVideoBuffering = false;
        ReleaseSource();

        Action<bool>? releaseHold = _setVideoHold;
        _getVideoPosition = null;
        _isVideoBusy = null;
        _setVideoHold = null;
        _isHoldingVideo = false;
        releaseHold?.Invoke(false);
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
            Volume = 1.0,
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
            _audioPlayer!.IsMuted = false;
            _audioPlayer.Volume = 1.0;
            _audioPlayer.Source = nextSource;

            previousSource?.Dispose();
            if (!string.Equals(previousUrl, _audioUrl, StringComparison.OrdinalIgnoreCase))
            {
                CompositionVideoBackdropHost.TryEvictWinInetCache(previousUrl);
            }

            VideoWallpaperLog.Info("AudioSync", "Open", $"a{gen}  source={VideoWallpaperLog.SummarizeUrl(_audioUrl)}");
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Warn("AudioSync", "OpenFail", $"source={VideoWallpaperLog.SummarizeUrl(_audioUrl)}", ex);
            _isAudioOpening = false;
            _isAudioBuffering = false;
            _isAudioOpened = false;
            ReleaseSource();
            SetVideoHold(false);
        }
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

        bool videoBusy = _isVideoBuffering || (_isVideoBusy?.Invoke() ?? false);
        bool shouldPlayAudio = _isAudioOpened && !audioBusy && !_isVideoPaused && !videoBusy;

        if (shouldPlayAudio)
        {
            if (_audioPlayer != null && _audioPlayer.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                Safe.TryIgnore(() => _audioPlayer.Play(), "VideoBackdropAudioSync.Play");
            }
        }
        else
        {
            PauseAudioPlayer();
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
        if (_audioPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            Safe.TryIgnore(() => _audioPlayer.Pause(), "VideoBackdropAudioSync.Pause");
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

        CompositionVideoBackdropHost.TryEvictWinInetCache(urlToEvict);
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

            if (_pendingSeekToVideoPosition)
            {
                _pendingSeekToVideoPosition = false;
                if (!_isLive && _getVideoPosition != null)
                {
                    (TimeSpan videoPos, bool videoCanSeek) = _getVideoPosition();
                    if (videoCanSeek && _audioPlayer.PlaybackSession.CanSeek && videoPos > TimeSpan.Zero)
                    {
                        Safe.TryIgnore(() => _audioPlayer.PlaybackSession.Position = videoPos, "VideoBackdropAudioSync.SeekOnUnmute");
                    }
                }
            }

            VideoWallpaperLog.Info("AudioSync", "Opened", $"a{gen}  seek={_audioPlayer.PlaybackSession.CanSeek}");
            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioMediaOpened");
    }

    private void OnAudioMediaEnded(MediaPlayer sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation)) return;
            VideoWallpaperLog.Info("AudioSync", "Ended", $"a{gen}");
        }).FireAndForget("VideoBackdropAudioSync.OnAudioMediaEnded");
    }

    private void OnAudioMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        int gen = Volatile.Read(ref _generation);
        string msg = $"{args.Error}: {args.ErrorMessage ?? args.ExtendedErrorCode?.Message ?? "Audio failed"}";
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || gen != Volatile.Read(ref _generation)) return;

            VideoWallpaperLog.Warn("AudioSync", "Failed", $"a{gen}  {msg}");
            _audioUrl = null;
            _pendingSeekToVideoPosition = false;
            _isAudioOpening = false;
            _isAudioBuffering = false;
            _isAudioOpened = false;
            ReleaseSource();
            SetVideoHold(false);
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
