using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using MetroHub.Core.Media;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Media;

public readonly record struct OnlineVideoPlaybackState(
    bool IsActive,
    bool IsPaused,
    bool IsMuted,
    double Volume,
    TimeSpan Position,
    TimeSpan Duration,
    bool CanSeek,
    bool IsLive,
    bool CanGoPrevious,
    bool CanGoNext,
    IReadOnlyList<ResolvedVideoQuality> AvailableQualities,
    int ActiveQualityHeight,
    bool IsBuffering = false,
    bool IsBehindLive = false,
    bool IsAudioOnly = false,
    bool IsShuffleEnabled = false,
    bool IsDeferredStartup = false)
{
    public OnlineVideoPlaybackState(
        bool isActive,
        bool isPaused,
        bool isMuted,
        double volume,
        TimeSpan position,
        TimeSpan duration,
        bool canSeek,
        bool isLive,
        bool canGoPrevious,
        bool canGoNext)
        : this(isActive, isPaused, isMuted, volume, position, duration, canSeek, isLive, canGoPrevious, canGoNext, [], 0, false, false, false, false)
    {
    }
}

internal enum OnlineVideoRetryAction
{
    None,
    RetrySameHeight,
    FallbackTo1080p
}

internal readonly record struct MediaOutputSnapshot(
    bool IsActive,
    bool IsBuffering,
    double BufferingProgress,
    TimeSpan Position,
    TimeSpan Duration,
    bool CanSeek,
    uint NaturalWidth,
    uint NaturalHeight);

internal sealed record ProxyLeaseState(
    string RemoteUrl,
    IReadOnlyDictionary<string, string>? Headers,
    bool IsLiveSegmentStream,
    LocalMediaHeaderProxy.ProxyStreamLease Lease)
{
    public string LocalUrl => Lease.LocalUri.AbsoluteUri;
}

internal readonly record struct PendingVideoLogEntry(
    string Header,
    string SourceUrl,
    OnlineVideoResolution? Resolved,
    bool AudioReused,
    long ResolveMs);

/// <summary>
/// Owns online video playback state, quality selection, retry policy, proxy leases,
/// split-audio sync, drift heartbeat, and history metadata independently of backdrop chrome.
/// </summary>
public sealed class OnlineMediaEngine : IDisposable
{
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(20);

    private readonly Dispatcher _dispatcher;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<bool> _isActiveMode;
    private readonly Func<MediaOutputSnapshot> _getOutputSnapshot;
    private readonly Func<TimeSpan, TimeSpan?> _seekOutput;
    private readonly Action<bool> _pauseOutput;
    private readonly Action _resumeOutput;
    private readonly Action<double, bool> _applyOutputVolumeAndMute;
    private readonly Action _syncLoopTracking;
    private readonly Action _teardownOutput;
    private readonly Func<CancellationToken> _beginNewGeneration;
    private readonly Func<int> _getCurrentGeneration;
    private readonly Func<CancellationToken, Task> _reloadAsync;
    private readonly Action _triggerRetryReload;
    private readonly Func<OnlineVideoResolution, bool> _activateQualitySwap;

    private VideoBackdropAudioSync? _audioSync;
    private ProxyLeaseState? _videoProxyLease;
    private ProxyLeaseState? _audioProxyLease;
    private string? _currentAudioStreamUrl;
    private bool _isMuted;
    private double _volume = 1.0;
    private bool _isLive;
    private bool _isLiveBehind;
    private bool _isLiveResyncing;
    private bool _isAudioOnly;
    private bool _isPaused;
    private bool _isPausedByUser;
    private bool _isDeferredStartup;
    private bool _isDriftHeartbeatSubscribed;
    private bool _isDisposed;

    private string? _lastFailedUrl;
    private DateTime _lastRetryUtc;
    private bool _retriedSameHeight;
    private bool _force1080Fallback;

    private IReadOnlyList<ResolvedVideoQuality> _qualities = [];
    private int _activeQualityHeight;
    private OnlineVideoResolution? _currentResolution;
    private string? _pendingRestoreUrl;
    private TimeSpan? _pendingRestorePosition;
    private bool _pendingRestorePaused;
    private PendingVideoLogEntry? _pendingVideoLog;
    private bool _isShuffleEnabled;
    private int _shuffleSkipCount;

    public bool IsMuted => _isMuted;
    public bool IsShuffleEnabled => _isShuffleEnabled;
    public bool IsPaused => _isPaused;
    public bool IsPausedByUser => _isPausedByUser;
    public double Volume => _volume;
    public bool IsLive => _isLive;
    public bool IsLiveBehind => _isLiveBehind;
    public bool IsLiveResyncing => _isLiveResyncing;
    public bool IsAudioOnly => _isAudioOnly;
    public bool Force1080Fallback => _force1080Fallback;
    public string? CurrentAudioStreamUrl => _currentAudioStreamUrl;
    public int ActiveQualityHeight => _activeQualityHeight;
    public IReadOnlyList<ResolvedVideoQuality> Qualities => _qualities;
    public OnlineVideoResolution? CurrentResolution => _currentResolution;
    internal ProxyLeaseState? VideoProxyLease => _videoProxyLease;
    internal ProxyLeaseState? AudioProxyLease => _audioProxyLease;
    internal VideoBackdropAudioSync? AudioSync => _audioSync;
    internal bool IsHoldingVideoForAudio => _audioSync?.IsHoldingVideo == true;
    internal string? PendingRestoreUrl => _pendingRestoreUrl;
    internal TimeSpan? PendingRestorePosition => _pendingRestorePosition;
    internal bool PendingRestorePaused => _pendingRestorePaused;

    public event Action? StateChanged;
    public event Action<bool>? ShuffleChanged;

    internal OnlineMediaEngine(
        Dispatcher dispatcher,
        Func<AppSettings> settingsProvider,
        Func<bool> isActiveMode,
        Func<MediaOutputSnapshot> getOutputSnapshot,
        Func<TimeSpan, TimeSpan?> seekOutput,
        Action<bool> pauseOutput,
        Action resumeOutput,
        Action<double, bool> applyOutputVolumeAndMute,
        Action syncLoopTracking,
        Action teardownOutput,
        Func<CancellationToken> beginNewGeneration,
        Func<int> getCurrentGeneration,
        Func<CancellationToken, Task> reloadAsync,
        Action triggerRetryReload,
        Func<OnlineVideoResolution, bool> activateQualitySwap)
    {
        _dispatcher = dispatcher;
        _settingsProvider = settingsProvider;
        _isActiveMode = isActiveMode;
        _getOutputSnapshot = getOutputSnapshot;
        _seekOutput = seekOutput;
        _pauseOutput = pauseOutput;
        _resumeOutput = resumeOutput;
        _applyOutputVolumeAndMute = applyOutputVolumeAndMute;
        _syncLoopTracking = syncLoopTracking;
        _teardownOutput = teardownOutput;
        _beginNewGeneration = beginNewGeneration;
        _getCurrentGeneration = getCurrentGeneration;
        _reloadAsync = reloadAsync;
        _triggerRetryReload = triggerRetryReload;
        _activateQualitySwap = activateQualitySwap;

        double initialVolume = Math.Clamp(_settingsProvider().OnlineVideoVolume, 0.0, 1.0);
        _volume = initialVolume;
        _isMuted = initialVolume <= 0.001;
    }

    internal void NotifyStateChanged() => StateChanged?.Invoke();

    public bool ToggleMute()
    {
        if (_isMuted && _volume <= 0.001)
        {
            _volume = 0.5;
            _settingsProvider().OnlineVideoVolume = _volume;
            SettingsService.Instance.Save();
        }

        _isMuted = !_isMuted;
        ApplyMuteState();
        StateChanged?.Invoke();
        return _isMuted;
    }

    public void SetVolume(double volume, bool persist = false)
    {
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        _volume = clamped;
        _isMuted = clamped <= 0.001;
        ApplyMuteState();
        if (persist)
        {
            _settingsProvider().OnlineVideoVolume = clamped;
            SettingsService.Instance.Save();
        }
        StateChanged?.Invoke();
    }

    public bool TogglePlayPause()
    {
        if (!_isActiveMode()) return false;

        _isPausedByUser = !_isPausedByUser;
        if (!_isPausedByUser && _isDeferredStartup)
        {
            _isDeferredStartup = false;
            _triggerRetryReload();
            StateChanged?.Invoke();
            return false;
        }

        if (_isPausedByUser)
        {
            if (_isLive)
            {
                _isLiveBehind = true;
            }
            Pause(hideBackdropWindow: false);
        }
        else
        {
            Resume();
        }

        StateChanged?.Invoke();
        return _isPausedByUser;
    }

    public void Pause(bool hideBackdropWindow = true)
    {
        if (_isAudioOnly && !_isPausedByUser)
        {
            return;
        }

        if (_isLive && _getOutputSnapshot().IsActive)
        {
            _isLiveBehind = true;
        }
        _isPaused = true;
        _audioSync?.SetVideoPaused(true);
        SyncDriftHeartbeat();
        _pauseOutput(hideBackdropWindow);
    }

    public void Resume()
    {
        if (_isPausedByUser) return;
        _isPaused = false;
        _audioSync?.SetVideoPaused(false);
        _resumeOutput();
        SyncDriftHeartbeat();
    }

    public void Seek(TimeSpan position)
    {
        if (!_isActiveMode() || _isLive) return;
        if (_seekOutput(position) is not TimeSpan target) return;

        _audioSync?.NotifyVideoSeeked(target);
        StateChanged?.Invoke();
    }

    public void ToggleShuffle()
    {
        _isShuffleEnabled = !_isShuffleEnabled;
        _shuffleSkipCount = 0;
        ShuffleChanged?.Invoke(_isShuffleEnabled);
        StateChanged?.Invoke();
    }

    public bool HandleMediaEnded() => _isShuffleEnabled && !_isLive && StepHistory(1);

    internal bool TrySkipDeadShuffleLink()
    {
        if (!_isShuffleEnabled || _shuffleSkipCount >= 2) return false;
        _shuffleSkipCount++;
        return StepHistory(1);
    }

    internal void ResetShuffleSkipCount() => _shuffleSkipCount = 0;

    public bool StepHistory(int delta)
    {
        var settings = _settingsProvider();
        string? nextUrl = _isShuffleEnabled
            ? PickRandomHistoryUrl(settings.OnlineVideoHistory, settings.OnlineVideoUrl, Random.Shared)
            : ResolveAdjacentHistoryUrl(settings.OnlineVideoHistory, settings.OnlineVideoUrl, delta);
        if (nextUrl is null)
        {
            return false;
        }

        settings.OnlineVideoUrl = nextUrl;
        SettingsService.Instance.NotifyChanged(nameof(AppSettings.OnlineVideoUrl));
        return true;
    }

    public bool SelectVideo(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        var settings = _settingsProvider();
        if (!_isActiveMode()) return false;

        string trimmed = url.Trim();
        if (string.Equals(settings.OnlineVideoUrl?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        settings.OnlineVideoUrl = trimmed;
        SettingsService.Instance.NotifyChanged(nameof(AppSettings.OnlineVideoUrl));
        return true;
    }

    public bool SelectQuality(int height)
    {
        var settings = _settingsProvider();
        if (!_isActiveMode() || string.IsNullOrWhiteSpace(settings.OnlineVideoUrl))
        {
            return false;
        }

        int normalized = BackdropCatalog.NormalizeOnlineVideoHeight(height);
        string trimmedUrl = settings.OnlineVideoUrl.Trim();
        int idx = FindHistoryItemIndex(settings.OnlineVideoHistory, trimmedUrl);
        int? currentPreferred = idx >= 0 ? settings.OnlineVideoHistory[idx].PreferredHeight : null;
        bool changed = currentPreferred != normalized || _force1080Fallback;
        _force1080Fallback = false;
        if (!changed && _activeQualityHeight == normalized)
        {
            return false;
        }

        SetHistoryPreferredHeight(settings, trimmedUrl, normalized);
        SettingsService.Instance.Save();
        ResetRetryState();
        HotSwapQualityAsync(_beginNewGeneration())
            .FireAndForget("OnlineMediaEngine.HotSwapQuality");
        return true;
    }

    public bool JumpToLive()
    {
        var settings = _settingsProvider();
        if (!_isActiveMode() || string.IsNullOrWhiteSpace(settings.OnlineVideoUrl) || !_isLive)
        {
            return false;
        }

        _isPausedByUser = false;
        _isPaused = false;
        _isLiveBehind = false;
        ClearPendingRestore();
        ResyncLiveAsync(_beginNewGeneration()).FireAndForget("OnlineMediaEngine.JumpToLive");
        return true;
    }

    public OnlineVideoPlaybackState GetPlaybackState()
    {
        var settings = _settingsProvider();
        bool isActiveMode = _isActiveMode();
        bool canStep = isActiveMode && settings.OnlineVideoHistory is { Count: > 1 };

        if (!isActiveMode)
        {
            return new OnlineVideoPlaybackState(false, false, _isMuted, _volume, TimeSpan.Zero, TimeSpan.Zero, false, false, false, false);
        }

        MediaOutputSnapshot snap = _getOutputSnapshot();
        bool isActive = snap.IsActive || _isLiveResyncing;
        bool isBuffering = snap.IsBuffering || _isLiveResyncing;
        TimeSpan duration = snap.Duration > TimeSpan.Zero && snap.Duration < TimeSpan.FromDays(1) ? snap.Duration : TimeSpan.Zero;
        TimeSpan position = snap.Position;
        if (duration > TimeSpan.Zero && position > duration) position = duration;
        else if (position < TimeSpan.Zero) position = TimeSpan.Zero;

        bool isLive = _isLive || _isLiveResyncing;
        return new OnlineVideoPlaybackState(
            isActive,
            _isPausedByUser,
            _isMuted,
            _volume,
            position,
            duration,
            !_isLive && snap.CanSeek && duration > TimeSpan.Zero,
            isLive,
            canStep,
            canStep,
            _qualities,
            _activeQualityHeight,
            isBuffering,
            isLive && (_isLiveBehind || _isPausedByUser),
            _isAudioOnly,
            _isShuffleEnabled,
            _isDeferredStartup);
    }

    public OnlineVideoInfo GetVideoInfo()
    {
        if (!_isActiveMode())
        {
            return new OnlineVideoInfo("—", "—", "—", "Idle", "—", "—");
        }

        MediaOutputSnapshot snap = _getOutputSnapshot();
        return OnlineVideoResolver.FormatOnlineVideoInfo(
            _currentResolution,
            _activeQualityHeight,
            snap.NaturalWidth,
            snap.NaturalHeight,
            snap.IsActive || _isLiveResyncing,
            _isPausedByUser,
            snap.IsBuffering || _isLiveResyncing,
            snap.BufferingProgress,
            _isLive || _isLiveResyncing);
    }

    internal void EnterDeferredStartup(bool isAudioOnly, bool isLive)
    {
        _isDeferredStartup = true;
        _isAudioOnly = isAudioOnly;
        _isLive = isLive;
        _isPaused = true;
        _isPausedByUser = true;
        StateChanged?.Invoke();
    }

    internal void SetResolvedState(OnlineVideoResolution resolved, string sourceUrl, long resolveElapsedMs)
    {
        if (_isDeferredStartup)
        {
            _isDeferredStartup = false;
            _isPausedByUser = false;
        }
        _qualities = resolved.Qualities ?? [];
        _activeQualityHeight = ResolveActiveQualityHeight(resolved);
        _currentResolution = resolved;
        _isAudioOnly = resolved.IsAudioOnly;
        string site = VideoWallpaperLog.FormatSourceLabel(sourceUrl).Split(' ')[0];
        string tag = resolved.IsAudioOnly
            ? "Audio"
            : (resolved.IsLive ? "Live" : BackdropCatalog.FormatOnlineVideoQualityLabel(_activeQualityHeight));
        _pendingVideoLog = new PendingVideoLogEntry($"Playing ({tag} · {site})", sourceUrl, resolved, false, resolveElapsedMs);
    }

    internal void SetLocalVideoLog(string videoSource) =>
        _pendingVideoLog = new PendingVideoLogEntry("Playing (Local Video)", videoSource, null, false, 0);

    internal void BeginActivation(string? trimmedAudioUrl, bool isLive, bool startPaused, bool hasSplitAudio, bool effectiveMuted)
    {
        _currentAudioStreamUrl = trimmedAudioUrl;
        _isLiveResyncing = false;
        _isLive = isLive;
        if (!isLive || !startPaused) _isLiveBehind = false;
        _isPaused = startPaused;
        _isPausedByUser = startPaused;
        if (!hasSplitAudio)
        {
            _audioSync?.Stop();
            SyncDriftHeartbeat();
        }
        else if (!effectiveMuted)
        {
            // Keep existing audio sync alive when reusing the same URL; Configure handles reuse.
        }
    }

    internal bool HasMatchingPendingRestore(string? url) =>
        !string.IsNullOrEmpty(_pendingRestoreUrl) &&
        string.Equals(_pendingRestoreUrl, url?.Trim(), StringComparison.OrdinalIgnoreCase);

    internal void CommitProxyLeases(
        ProxyLeaseState? nextVideoLease,
        ProxyLeaseState? nextAudioLease,
        LocalMediaHeaderProxy.ProxyStreamLease? obsoleteVideoLease,
        LocalMediaHeaderProxy.ProxyStreamLease? obsoleteAudioLease)
    {
        _videoProxyLease = nextVideoLease;
        _audioProxyLease = nextAudioLease;
        DisposeProxyLease(obsoleteVideoLease);
        DisposeProxyLease(obsoleteAudioLease);
    }

    internal void ClearAudioProxyLeaseReferenceIfSame(ProxyLeaseState? lease)
    {
        if (ReferenceEquals(_audioProxyLease, lease))
        {
            _audioProxyLease = null;
        }
    }

    internal void ConfigureAudioSync(
        string? audioUrl,
        bool isLive,
        bool isMuted,
        bool isVideoPaused,
        Func<(TimeSpan Position, bool CanSeek)> getVideoPosition,
        Func<bool> isVideoBusy,
        Action<bool> setVideoHold)
    {
        _audioSync ??= new VideoBackdropAudioSync(_dispatcher, OnCompanionAudioFailed);
        _audioSync.SetVolume(_volume);
        _audioSync.Configure(audioUrl, isLive, isMuted, isVideoPaused, getVideoPosition, isVideoBusy, setVideoHold);
    }

    internal void ClearAudioOnNoHost()
    {
        _currentAudioStreamUrl = null;
        _audioSync?.Stop();
        SyncDriftHeartbeat();
        DisposeActiveProxyLeases();
    }

    internal void ResetPlaybackState()
    {
        _currentAudioStreamUrl = null;
        _isLive = false;
        _isAudioOnly = false;
        _isLiveBehind = false;
        _isPaused = false;
        _isPausedByUser = false;
        _isDeferredStartup = false;
        ClearPendingRestore();
        ClearQualityState();
        _syncLoopTracking();
        _audioSync?.Stop();
        SyncDriftHeartbeat();
        DisposeActiveProxyLeases();
        StateChanged?.Invoke();
    }

    internal void ClearQualityState()
    {
        _qualities = [];
        _activeQualityHeight = 0;
        _currentResolution = null;
    }

    internal void ClearPendingRestore()
    {
        _pendingRestoreUrl = null;
        _pendingRestorePosition = null;
        _pendingRestorePaused = false;
    }

    internal void ResetRetryState()
    {
        _lastFailedUrl = null;
        _lastRetryUtc = DateTime.MinValue;
        _retriedSameHeight = false;
        _force1080Fallback = false;
    }

    internal void ApplyPendingRestore()
    {
        string? activeUrl = _settingsProvider().OnlineVideoUrl?.Trim();
        TimeSpan? targetPos = _pendingRestorePosition;
        bool wasPaused = _pendingRestorePaused;
        bool matchesUrl = !string.IsNullOrEmpty(_pendingRestoreUrl) &&
                          string.Equals(_pendingRestoreUrl, activeUrl, StringComparison.OrdinalIgnoreCase);
        ClearPendingRestore();

        if (!matchesUrl || _isLive)
        {
            _audioSync?.SetQualitySwapHold(false);
            return;
        }

        if (targetPos is TimeSpan pos && pos >= TimeSpan.Zero)
        {
            TimeSpan target = pos > TimeSpan.Zero ? (_seekOutput(pos) ?? pos) : pos;
            _audioSync?.NotifyVideoSeeked(target);
        }

        _audioSync?.SetQualitySwapHold(false);
        if (wasPaused)
        {
            _isPausedByUser = true;
            Pause(hideBackdropWindow: false);
        }
    }

    internal void NotifyVideoOpened() => _audioSync?.NotifyVideoOpened();
    internal void NotifyVideoBuffering(bool isBuffering)
    {
        _audioSync?.NotifyVideoBuffering(isBuffering);
        StateChanged?.Invoke();
    }

    internal void NotifyVideoLooped(TimeSpan position) => _audioSync?.NotifyVideoLooped(position);

    internal void ApplyMuteState()
    {
        if (!_isActiveMode()) return;

        _syncLoopTracking();
        if (_currentAudioStreamUrl != null)
        {
            _applyOutputVolumeAndMute(_volume, true);
            _audioSync?.SetVolume(_volume);
            _audioSync?.SetMuted(_isMuted);
            SyncDriftHeartbeat();
            return;
        }

        _audioSync?.Stop();
        SyncDriftHeartbeat();
        _applyOutputVolumeAndMute(_volume, _isMuted);
    }

    internal void SyncDriftHeartbeat()
    {
        bool shouldSubscribe =
            !_isDisposed &&
            !_isPaused &&
            !_isMuted &&
            _currentAudioStreamUrl != null &&
            _audioSync is { HasSource: true } &&
            _getOutputSnapshot().IsActive;

        if (shouldSubscribe == _isDriftHeartbeatSubscribed) return;

        if (shouldSubscribe) WidgetHeartbeatService.SecondTick += OnDriftHeartbeatTick;
        else WidgetHeartbeatService.SecondTick -= OnDriftHeartbeatTick;
        _isDriftHeartbeatSubscribed = shouldSubscribe;
    }

    internal void EmitPendingPlaybackCard(string hostName, uint naturalW, uint naturalH, string durText, bool canSeek, double openMs)
    {
        if (_pendingVideoLog is not { } p) return;
        _pendingVideoLog = null;
        string vol = _isMuted ? "Muted" : string.Create(CultureInfo.InvariantCulture, $"Volume {Math.Round(_volume * 100)}%");
        string open = openMs > 0 ? string.Create(CultureInfo.InvariantCulture, $", {openMs:0} ms open") : string.Empty;

        if (p.Resolved is { } r)
        {
            string src = VideoWallpaperLog.FormatSourceLabel(p.SourceUrl);
            string source = p.ResolveMs >= 100 ? string.Create(CultureInfo.InvariantCulture, $"{src}, yt-dlp {p.ResolveMs / 1000.0:0.0}s") : $"{src}, Cache Hit";
            string audio = string.IsNullOrWhiteSpace(r.AudioMeta) || r.AudioMeta == "None" ? "None" : $"{r.AudioMeta}, {vol}{(p.AudioReused ? " (reused)" : string.Empty)}";
            string? available = r.Qualities is { Count: > 0 } ? string.Join(", ", r.Qualities.Select(q => $"{q.Label}{(string.IsNullOrEmpty(q.CodecShort) ? string.Empty : $" ({q.CodecShort})")}{(q.Height == _activeQualityHeight ? " [active]" : string.Empty)}")) : null;
            string playback = r.IsLive ? $"{hostName}{open}, Live" : $"{hostName}{open}, {(canSeek ? "Seekable" : "Non-seekable")}, Duration {durText}";
            VideoWallpaperLog.Card(p.Header, ("Title", r.Title), ("Source", source), ("Playing", r.VideoSummary ?? $"{naturalW}x{naturalH}"), ("Audio", audio), ("Available", available), ("Playback", playback));
            return;
        }

        string size = File.Exists(p.SourceUrl) ? string.Create(CultureInfo.InvariantCulture, $", {new FileInfo(p.SourceUrl).Length / (1024.0 * 1024.0):0.1} MB") : string.Empty;
        VideoWallpaperLog.Card(p.Header, ("Title", Path.GetFileName(p.SourceUrl)), ("Source", $"{p.SourceUrl}{size}"), ("Playing", naturalW > 0 ? $"{naturalW}x{naturalH}" : null), ("Audio", vol), ("Playback", $"{hostName}{open}, {(canSeek ? "Seekable" : "Non-seekable")}, Duration {durText}"));
    }

    internal async Task HotSwapQualityAsync(CancellationToken ct)
    {
        if (_isDisposed || ct.IsCancellationRequested) return;

        var settings = _settingsProvider();
        if (!_isActiveMode()) return;

        if (!_getOutputSnapshot().IsActive || string.IsNullOrWhiteSpace(settings.OnlineVideoUrl))
        {
            await _reloadAsync(ct).ConfigureAwait(true);
            return;
        }

        int currentGen = _getCurrentGeneration();
        string url = settings.OnlineVideoUrl.Trim();
        int targetHeight = _force1080Fallback ? 1080 : GetEffectiveOnlineVideoHeight(settings, url);

        try
        {
            OnlineVideoResolution resolved = await OnlineVideoResolver.Instance
                .ResolveAsync(url, targetHeight, null, ct)
                .ConfigureAwait(true);

            if (_isDisposed || ct.IsCancellationRequested || currentGen != _getCurrentGeneration()) return;

            settings = _settingsProvider();
            if (!_isActiveMode() || !string.Equals(settings.OnlineVideoUrl?.Trim(), url, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _qualities = resolved.Qualities ?? [];
            int nextHeight = ResolveActiveQualityHeight(resolved);

            if (string.IsNullOrEmpty(resolved.StreamUrl))
            {
                _activeQualityHeight = 0;
                await _reloadAsync(ct).ConfigureAwait(true);
                return;
            }

            string? resolvedAudioUrl = string.IsNullOrWhiteSpace(resolved.AudioStreamUrl) ? null : resolved.AudioStreamUrl.Trim();
            bool isLiveAudioSegmentStream = resolved.RequiresLiveSegmentProxy &&
                                            resolvedAudioUrl is not null &&
                                            !string.Equals(resolved.AudioFileExtension, "m3u8", StringComparison.OrdinalIgnoreCase) &&
                                            !resolvedAudioUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

            if (_getOutputSnapshot().IsActive &&
                IsSameStreamTarget(_activeLoadedVideoUrl, _videoProxyLease, resolved.StreamUrl, resolved.HttpHeaders, resolved.FileExtension, resolved.RequiresLiveSegmentProxy) &&
                IsSameStreamTarget(_currentAudioStreamUrl, _audioProxyLease, resolvedAudioUrl, resolved.AudioHttpHeaders, resolved.AudioFileExtension, isLiveAudioSegmentStream))
            {
                _activeQualityHeight = nextHeight;
                _currentResolution = resolved;
                StateChanged?.Invoke();
                VideoWallpaperLog.Info("Backdrop", "Quality", $"Already playing {BackdropCatalog.FormatOnlineVideoQualityLabel(nextHeight)}");
                return;
            }

            OnlineVideoPlaybackState playbackState = GetPlaybackState();
            bool hasPendingForUrl = HasMatchingPendingRestore(url);
            TimeSpan? savedPos = (!_isLive && !resolved.IsLive && playbackState.CanSeek)
                ? playbackState.Position
                : (hasPendingForUrl ? _pendingRestorePosition : null);
            bool wasPaused = _isPausedByUser || (hasPendingForUrl && _pendingRestorePaused);

            int prevHeight = _activeQualityHeight;
            _pendingRestoreUrl = url;
            _pendingRestorePosition = savedPos;
            _pendingRestorePaused = wasPaused;
            _activeQualityHeight = nextHeight;
            _currentResolution = resolved;

            bool sameSplitAudio = resolvedAudioUrl is not null &&
                                  IsSameStreamTarget(_currentAudioStreamUrl, _audioProxyLease, resolvedAudioUrl, resolved.AudioHttpHeaders, resolved.AudioFileExtension, isLiveAudioSegmentStream);
            if (sameSplitAudio && _audioSync is { HasSource: true })
            {
                _audioSync.SetQualitySwapHold(true);
            }

            string prevLabel = BackdropCatalog.FormatOnlineVideoQualityLabel(prevHeight);
            string nextLabel = BackdropCatalog.FormatOnlineVideoQualityLabel(nextHeight);
            string site = VideoWallpaperLog.FormatSourceLabel(url).Split(' ')[0];
            _pendingVideoLog = new PendingVideoLogEntry($"Quality Changed ({prevLabel} -> {nextLabel} · {site})", url, resolved, sameSplitAudio, 0);

            if (!_activateQualitySwap(resolved))
            {
                _audioSync?.SetQualitySwapHold(false);
                ClearPendingRestore();
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            Safe.Ignore(ex, "OnlineMediaEngine.HotSwapQualityAsync");
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "OnlineMediaEngine.HotSwapQualityAsync", "Backdrop", "Failed", $"g{currentGen}  hot-swap failed");
            _audioSync?.SetQualitySwapHold(false);
            StateChanged?.Invoke();
        }
    }

    private string? _activeLoadedVideoUrl;
    internal void SetActiveLoadedVideoUrl(string? url) => _activeLoadedVideoUrl = url;
    internal void ClearLiveResyncing() => _isLiveResyncing = false;

    private async Task ResyncLiveAsync(CancellationToken ct)
    {
        int gen = _getCurrentGeneration();
        _isLiveResyncing = true;
        _teardownOutput();
        try
        {
            await _reloadAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            if (gen == _getCurrentGeneration())
            {
                _isLiveResyncing = false;
                StateChanged?.Invoke();
            }
        }
    }

    internal (TimeSpan? SavedPos, bool WasPaused) CaptureFailureRestoreState(string activeUrl, TimeSpan fallbackCompPos)
    {
        bool hasPendingForUrl = HasMatchingPendingRestore(activeUrl);
        OnlineVideoPlaybackState playbackState = GetPlaybackState();
        TimeSpan livePos = (!_isLive && playbackState.CanSeek && playbackState.Position > TimeSpan.Zero)
            ? playbackState.Position
            : (!_isLive && fallbackCompPos > TimeSpan.Zero ? fallbackCompPos : TimeSpan.Zero);
        return (livePos > TimeSpan.Zero ? livePos : (hasPendingForUrl ? _pendingRestorePosition : null),
            _isPausedByUser || (hasPendingForUrl && _pendingRestorePaused));
    }

    internal void SetPendingRestore(string url, TimeSpan? position, bool wasPaused)
    {
        _pendingRestoreUrl = url;
        _pendingRestorePosition = position;
        _pendingRestorePaused = wasPaused;
    }

    internal OnlineVideoRetryAction ResolveRetry(string? url, DateTime utcNow, int requestedMaxHeight)
    {
        if (string.IsNullOrWhiteSpace(url)) return OnlineVideoRetryAction.None;

        string trimmed = url.Trim();
        bool sameUrl = string.Equals(_lastFailedUrl, trimmed, StringComparison.Ordinal);
        bool withinCooldown = _lastRetryUtc != DateTime.MinValue && (utcNow - _lastRetryUtc) < RetryCooldown;

        if (!sameUrl)
        {
            if (withinCooldown) return OnlineVideoRetryAction.None;
            _lastFailedUrl = trimmed;
            _lastRetryUtc = utcNow;
            _retriedSameHeight = true;
            return OnlineVideoRetryAction.RetrySameHeight;
        }

        if (!_retriedSameHeight)
        {
            _lastRetryUtc = utcNow;
            _retriedSameHeight = true;
            return OnlineVideoRetryAction.RetrySameHeight;
        }

        if (!_force1080Fallback && BackdropCatalog.NormalizeOnlineVideoHeight(requestedMaxHeight) > 1080)
        {
            _force1080Fallback = true;
            _lastRetryUtc = utcNow;
            return OnlineVideoRetryAction.FallbackTo1080p;
        }

        if (!withinCooldown)
        {
            _lastRetryUtc = utcNow;
            return OnlineVideoRetryAction.RetrySameHeight;
        }

        return OnlineVideoRetryAction.None;
    }

    internal bool TryConsumeRetry(string? url, DateTime utcNow) =>
        ResolveRetry(url, utcNow, 1080) != OnlineVideoRetryAction.None;

    private void OnDriftHeartbeatTick(DateTime utcNow) => _audioSync?.TickDriftSync(utcNow);

    private void OnCompanionAudioFailed(string failedUrl, string errorMessage)
    {
        if (_isDisposed) return;

        _currentAudioStreamUrl = null;
        DisposeAudioProxyLease();
        SyncDriftHeartbeat();

        var settings = _settingsProvider();
        if (!_isActiveMode()) return;

        if (!string.IsNullOrWhiteSpace(settings.OnlineVideoUrl) &&
            TryConsumeRetry(settings.OnlineVideoUrl, DateTime.UtcNow))
        {
            string url = settings.OnlineVideoUrl.Trim();
            OnlineVideoPlaybackState playbackState = GetPlaybackState();
            _pendingRestoreUrl = url;
            _pendingRestorePosition = (!_isLive && playbackState.CanSeek && playbackState.Position > TimeSpan.Zero)
                ? playbackState.Position
                : null;
            _pendingRestorePaused = _isPausedByUser;
            VideoWallpaperLog.Info(
                "AudioSync",
                "Retry",
                $"re-resolving OnlineVideo after audio failure  url={VideoWallpaperLog.SummarizeUrl(settings.OnlineVideoUrl)}  failed={VideoWallpaperLog.SummarizeUrl(failedUrl)}");
            OnlineVideoResolver.Instance.Invalidate(settings.OnlineVideoUrl);
            _triggerRetryReload();
        }
        else
        {
            VideoWallpaperLog.Warn(
                "AudioSync",
                "Retry",
                $"skipped (cooldown/already retried); continuing video silently  url={VideoWallpaperLog.SummarizeUrl(settings.OnlineVideoUrl)}  error={errorMessage}");
        }
    }

    internal void DisposeActiveProxyLeases()
    {
        LocalMediaHeaderProxy.ProxyStreamLease? videoLease = _videoProxyLease?.Lease;
        LocalMediaHeaderProxy.ProxyStreamLease? audioLease = _audioProxyLease?.Lease;
        _videoProxyLease = null;
        _audioProxyLease = null;
        DisposeProxyLease(videoLease);
        DisposeProxyLease(audioLease);
    }

    private void DisposeAudioProxyLease()
    {
        LocalMediaHeaderProxy.ProxyStreamLease? audioLease = _audioProxyLease?.Lease;
        _audioProxyLease = null;
        DisposeProxyLease(audioLease);
    }

    public void Dispose()
    {
        _isDisposed = true;
        if (_isDriftHeartbeatSubscribed)
        {
            WidgetHeartbeatService.SecondTick -= OnDriftHeartbeatTick;
            _isDriftHeartbeatSubscribed = false;
        }
        _audioSync?.Dispose();
        _audioSync = null;
        DisposeActiveProxyLeases();
        StateChanged = null;
        ShuffleChanged = null;
    }

    internal static int FindHistoryItemIndex(IReadOnlyList<OnlineVideoHistoryItem>? history, string? url)
    {
        if (history is null || string.IsNullOrWhiteSpace(url)) return -1;
        string trimmed = url.Trim();
        for (int i = 0; i < history.Count; i++)
        {
            if (string.Equals(history[i].Url?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    internal static int GetEffectiveOnlineVideoHeight(AppSettings settings, string? url)
    {
        int idx = FindHistoryItemIndex(settings.OnlineVideoHistory, url);
        if (idx >= 0 && settings.OnlineVideoHistory[idx].PreferredHeight is int preferred && preferred > 0)
        {
            return BackdropCatalog.NormalizeOnlineVideoHeight(preferred);
        }
        return BackdropCatalog.NormalizeOnlineVideoHeight(settings.OnlineVideoMaxHeight);
    }

    private static void SetHistoryPreferredHeight(AppSettings settings, string url, int height)
    {
        settings.OnlineVideoHistory ??= new();
        int idx = FindHistoryItemIndex(settings.OnlineVideoHistory, url);
        if (idx >= 0)
        {
            settings.OnlineVideoHistory[idx] = settings.OnlineVideoHistory[idx] with { PreferredHeight = height };
            return;
        }
        settings.OnlineVideoHistory.Insert(0, new OnlineVideoHistoryItem(url, url, PreferredHeight: height));
    }

    internal static string? ResolveAdjacentHistoryUrl(
        IReadOnlyList<OnlineVideoHistoryItem>? history,
        string? currentUrl,
        int delta)
    {
        if (history is null || history.Count <= 1 || delta == 0) return null;
        int currentIndex = FindHistoryItemIndex(history, currentUrl);
        int baseIndex = currentIndex >= 0 ? currentIndex : 0;
        int nextIndex = ((baseIndex + delta) % history.Count + history.Count) % history.Count;
        string? nextUrl = history[nextIndex].Url?.Trim();
        return string.IsNullOrWhiteSpace(nextUrl) ? null : nextUrl;
    }

    internal static string? PickRandomHistoryUrl(
        IReadOnlyList<OnlineVideoHistoryItem>? history,
        string? currentUrl,
        Random rng)
    {
        if (history is null || history.Count <= 1) return null;
        string trimmedCurrent = currentUrl?.Trim() ?? string.Empty;
        var candidates = history
            .Select(h => h.Url?.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u) && !string.Equals(u, trimmedCurrent, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return candidates.Count == 0 ? null : candidates[rng.Next(candidates.Count)];
    }

    internal static OnlineVideoResolution SyncOnlineVideoHistoryEntry(AppSettings settings, string rawUrl, OnlineVideoResolution resolved)
    {
        string trimmedUrl = rawUrl.Trim();
        if (string.IsNullOrEmpty(trimmedUrl) || string.IsNullOrWhiteSpace(resolved.Title)) return resolved;

        string? resolvedThumb = string.IsNullOrWhiteSpace(resolved.ThumbnailUrl) ? null : resolved.ThumbnailUrl.Trim();
        string? resolvedDuration = string.IsNullOrWhiteSpace(resolved.Duration) ? null : resolved.Duration.Trim();
        string? resolvedChannel = string.IsNullOrWhiteSpace(resolved.Channel) ? null : resolved.Channel.Trim();

        settings.OnlineVideoHistory ??= new();
        int existingIdx = FindHistoryItemIndex(settings.OnlineVideoHistory, trimmedUrl);
        if (existingIdx >= 0)
        {
            OnlineVideoHistoryItem item = settings.OnlineVideoHistory[existingIdx];
            OnlineVideoResolution effective = resolved.IsDirect
                ? resolved with
                {
                    Title = string.IsNullOrWhiteSpace(item.Title) ? resolved.Title : item.Title,
                    ThumbnailUrl = resolvedThumb ?? item.ThumbnailUrl,
                    Duration = resolvedDuration ?? item.Duration,
                    Channel = resolvedChannel ?? item.Channel,
                    IsAudioOnly = resolved.IsAudioOnly || item.IsAudioOnly
                }
                : resolved;

            OnlineVideoHistoryItem updated = item with
            {
                Title = effective.Title,
                ThumbnailUrl = resolvedThumb ?? item.ThumbnailUrl,
                Duration = resolvedDuration ?? item.Duration,
                Channel = resolvedChannel ?? item.Channel,
                IsLive = effective.IsLive || (item.IsLive && resolvedDuration is null),
                IsAudioOnly = effective.IsAudioOnly || item.IsAudioOnly
            };
            if (!Equals(item, updated))
            {
                settings.OnlineVideoHistory[existingIdx] = updated;
                SettingsService.Instance.Save();
            }
            return effective;
        }

        settings.OnlineVideoHistory.Insert(0, new OnlineVideoHistoryItem(
            trimmedUrl,
            resolved.Title,
            resolvedThumb,
            resolvedDuration,
            resolvedChannel,
            resolved.IsLive,
            resolved.IsAudioOnly));
        SettingsService.Instance.Save();
        return resolved;
    }

    internal static int ResolveActiveQualityHeight(OnlineVideoResolution resolved)
    {
        if (resolved.Qualities is { Count: > 0 })
        {
            foreach (ResolvedVideoQuality q in resolved.Qualities)
            {
                if (string.Equals(q.StreamUrl, resolved.StreamUrl, StringComparison.Ordinal)) return q.Height;
            }
        }
        return OnlineVideoResolver.TryParseResolvedHeight(resolved.StreamMeta) ?? 0;
    }

    internal static void DisposeProxyLease(LocalMediaHeaderProxy.ProxyStreamLease? lease)
    {
        if (lease is null) return;
        Safe.TryIgnore(lease.Dispose, "OnlineMediaEngine.DisposeProxyLease");
    }

    internal static void DisposeUncommittedLeases(
        ProxyLeaseState? nextVideoLease,
        ProxyLeaseState? previousVideoLease,
        ProxyLeaseState? nextAudioLease,
        ProxyLeaseState? previousAudioLease)
    {
        if (nextVideoLease is not null && !ReferenceEquals(nextVideoLease, previousVideoLease)) DisposeProxyLease(nextVideoLease.Lease);
        if (nextAudioLease is not null && !ReferenceEquals(nextAudioLease, previousAudioLease)) DisposeProxyLease(nextAudioLease.Lease);
    }

    internal static bool AreHeadersEqual(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        foreach (KeyValuePair<string, string> kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out string? otherValue) || !string.Equals(kv.Value, otherValue, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    internal static bool ShouldUseHeaderProxy(
        string url,
        IReadOnlyDictionary<string, string>? headers,
        string? fileExtension,
        bool isLiveSegmentStream,
        out Uri? uri)
    {
        uri = null;
        if ((!isLiveSegmentStream && !OnlineVideoResolver.NeedsHeaderProxy(headers)) ||
            string.Equals(fileExtension, "m3u8", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed))
        {
            return false;
        }
        if ((!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            parsed.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    internal static bool IsSameStreamTarget(
        string? activeLoadedUrl,
        ProxyLeaseState? activeLease,
        string? targetRemoteUrl,
        IReadOnlyDictionary<string, string>? targetHeaders,
        string? fileExtension = null,
        bool isLiveSegmentStream = false)
    {
        if (string.IsNullOrEmpty(targetRemoteUrl)) return string.IsNullOrEmpty(activeLoadedUrl) && activeLease is null;
        if (ShouldUseHeaderProxy(targetRemoteUrl, targetHeaders, fileExtension, isLiveSegmentStream, out _))
        {
            return activeLease is { } lease &&
                   lease.IsLiveSegmentStream == isLiveSegmentStream &&
                   string.Equals(lease.RemoteUrl, targetRemoteUrl, StringComparison.Ordinal) &&
                   AreHeadersEqual(lease.Headers, targetHeaders);
        }
        return activeLease is null && string.Equals(activeLoadedUrl, targetRemoteUrl, StringComparison.OrdinalIgnoreCase);
    }

    internal static (string? PlaybackUrl, ProxyLeaseState? NextLease, LocalMediaHeaderProxy.ProxyStreamLease? ObsoleteLease) PrepareProxyTarget(
        string? remoteUrl,
        IReadOnlyDictionary<string, string>? headers,
        string? fileExtension,
        bool isLiveSegmentStream,
        ProxyLeaseState? existingLease,
        LiveSegmentStitcher.LiveSequenceAnchor? liveAnchor = null)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) return (null, null, existingLease?.Lease);
        string trimmed = remoteUrl.Trim();
        if (!ShouldUseHeaderProxy(trimmed, headers, fileExtension, isLiveSegmentStream, out Uri? uri))
        {
            return (trimmed, null, existingLease?.Lease);
        }
        if (existingLease is not null &&
            existingLease.IsLiveSegmentStream == isLiveSegmentStream &&
            string.Equals(existingLease.RemoteUrl, trimmed, StringComparison.Ordinal) &&
            AreHeadersEqual(existingLease.Headers, headers))
        {
            return (existingLease.LocalUrl, existingLease, null);
        }
        LocalMediaHeaderProxy.ProxyStreamLease lease = LocalMediaHeaderProxy.Instance.Register(uri!, headers, fileExtension, isLiveSegmentStream, liveAnchor);
        var nextState = new ProxyLeaseState(trimmed, headers, isLiveSegmentStream, lease);
        return (nextState.LocalUrl, nextState, existingLease?.Lease);
    }
}
