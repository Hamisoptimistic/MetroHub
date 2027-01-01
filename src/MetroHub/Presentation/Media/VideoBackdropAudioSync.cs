using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using MetroHub.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Storage.Streams;

using MetroHub.Core.Media;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Media;

internal readonly record struct DriftCorrection(double PlaybackRate, bool ShouldSeek, bool UpdateCooldown);
internal readonly record struct Mp4SidxInfo(int InitEnd, int SidxStart, int SidxEnd, double? DurationSeconds);
internal enum PendingSeekStatus
{
    Pending,
    Advanced,
    TimedOut
}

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
    private const double SeekAdvanceClearMs = 200.0;
    private static readonly TimeSpan DriftCorrectionCooldown = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AudioSeekTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DriftSeekTimeoutBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SidxProbeTimeout = TimeSpan.FromSeconds(3);
    private const int SidxProbeInitialBytes = 8192;
    private const int SidxProbeMaxBytes = 65536;

    private readonly Dispatcher _dispatcher;
    private readonly Action<string, string>? _onAudioFailed;

    private MediaPlayer? _audioPlayer;
    private MediaSource? _currentAudioSource;
    private AdaptiveMediaSource? _currentAdaptiveSource;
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
    private bool _isAudioSeeking;
    private bool _holdVideoForAudioSeek;
    private bool _isAudioOpened;
    private bool _pendingSeekToVideoPosition;
    private bool _hasRetriedCurrentAudioUrl;
    private bool _isHoldingVideo;
    private bool _isDisposed;
    private int _generation;
    private int _seekToken;
    private TimeSpan _livePosOffset;
    private TimeSpan _audioSeekTarget;
    private DateTime _audioSeekStartedUtc = DateTime.MinValue;
    private DateTime _nextDriftAllowedUtc = DateTime.MinValue;
    private DateTime _lastDriftCorrectionUtc = DateTime.MinValue;
    private TimeSpan? _lastTickVideoPos;
    private DateTime _videoStallSinceUtc = DateTime.MinValue;
    private static readonly TimeSpan VideoFreezeGuardThreshold = TimeSpan.FromMilliseconds(500);
    private const double VideoMovedThresholdMs = 50.0;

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
        _lastDriftCorrectionUtc = DateTime.UtcNow;
        ResetVideoStallTracking();
        BeginAudioSeek(position, holdVideo: true, "VideoBackdropAudioSync.Seek");

        SyncPlaybackState();
    }

    public void SetVideoPaused(bool isPaused)
    {
        if (_isDisposed || _isVideoPaused == isPaused) return;
        _isVideoPaused = isPaused;
        ResetVideoStallTracking();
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
        _lastDriftCorrectionUtc = DateTime.UtcNow;
        ResetVideoStallTracking();
        if (!_isLive)
        {
            BeginAudioSeek(position, holdVideo: false, "VideoBackdropAudioSync.LoopSeek");
        }

        SyncPlaybackState();
    }

    internal static bool IsVideoFrozenBehindAudio(
        TimeSpan currentVideoPos,
        TimeSpan? lastVideoPos,
        TimeSpan currentAudioPos,
        DateTime utcNow,
        ref DateTime stallSinceUtc)
    {
        if (!lastVideoPos.HasValue || Math.Abs((currentVideoPos - lastVideoPos.Value).TotalMilliseconds) >= VideoMovedThresholdMs)
        {
            stallSinceUtc = DateTime.MinValue;
            return false;
        }

        if (stallSinceUtc == DateTime.MinValue)
        {
            stallSinceUtc = utcNow;
            return false;
        }

        return currentAudioPos > currentVideoPos && (utcNow - stallSinceUtc) >= VideoFreezeGuardThreshold;
    }

    private void ResetVideoStallTracking()
    {
        _lastTickVideoPos = null;
        _videoStallSinceUtc = DateTime.MinValue;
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

    internal static PendingSeekStatus EvaluatePendingSeek(
        TimeSpan seekTarget,
        TimeSpan currentAudioPos,
        bool isPlaying,
        DateTime seekStartedUtc,
        DateTime utcNow)
    {
        if (isPlaying && (currentAudioPos - seekTarget).TotalMilliseconds >= SeekAdvanceClearMs)
        {
            return PendingSeekStatus.Advanced;
        }

        if (seekStartedUtc != DateTime.MinValue && (utcNow - seekStartedUtc) >= AudioSeekTimeout)
        {
            return PendingSeekStatus.TimedOut;
        }

        return PendingSeekStatus.Pending;
    }

    public void TickDriftSync(DateTime utcNow)
    {
        if (_isDisposed ||
            _audioUrl == null ||
            _isMuted ||
            !_isAudioOpened ||
            _isAudioOpening ||
            _isVideoPaused ||
            _isQualitySwapHold ||
            _audioPlayer == null ||
            _getVideoPosition == null)
        {
            return;
        }

        bool videoBusyNow = _isVideoBusy?.Invoke() ?? false;
        if (_isVideoBuffering && !videoBusyNow)
        {
            _isVideoBuffering = false;
            _lastDriftCorrectionUtc = utcNow;
            SyncPlaybackState();
            return;
        }

        if (_isVideoBuffering || videoBusyNow)
        {
            return;
        }

        MediaPlaybackSession session = _audioPlayer.PlaybackSession;
        MediaPlaybackState state = session.PlaybackState;

        if (_isAudioSeeking)
        {
            TimeSpan currentAudioPos = session.Position;
            PendingSeekStatus status = EvaluatePendingSeek(
                _audioSeekTarget,
                currentAudioPos,
                state == MediaPlaybackState.Playing,
                _audioSeekStartedUtc,
                utcNow);
            if (status == PendingSeekStatus.Advanced)
            {
                ClearAudioSeek(resetBackoff: true);
                _lastDriftCorrectionUtc = utcNow;
                SyncPlaybackState();
            }
            else if (status == PendingSeekStatus.TimedOut)
            {
                VideoWallpaperLog.Warn(
                    "AudioSync",
                    "SeekTimeout",
                    $"target={_audioSeekTarget:mm\\:ss\\.fff}, pos={currentAudioPos:mm\\:ss\\.fff}, backoff={DriftSeekTimeoutBackoff.TotalSeconds:0}s");
                ClearAudioSeek(resetBackoff: false);
                _nextDriftAllowedUtc = utcNow + DriftSeekTimeoutBackoff;
                _lastDriftCorrectionUtc = utcNow;
                SyncPlaybackState();
            }
            return;
        }

        if (_isAudioBuffering || state != MediaPlaybackState.Playing || utcNow < _nextDriftAllowedUtc)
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
        bool videoFrozen = IsVideoFrozenBehindAudio(alignedVideoPos, _lastTickVideoPos, audioPos, utcNow, ref _videoStallSinceUtc);
        _lastTickVideoPos = alignedVideoPos;
        if (videoFrozen)
        {
            ResetPlaybackRate();
            return;
        }

        bool allowSeek = !_isLive && videoCanSeek && session.CanSeek;
        double currentRate = session.PlaybackRate;
        DriftCorrection correction = EvaluateDrift(alignedVideoPos, audioPos, utcNow, _lastDriftCorrectionUtc, currentRate, allowSeek);

        if (correction.ShouldSeek)
        {
            ResetPlaybackRate();
            if (allowSeek)
            {
                double driftMs = (alignedVideoPos - audioPos).TotalMilliseconds;
                BeginAudioSeek(alignedVideoPos, holdVideo: false, "VideoBackdropAudioSync.DriftSeek");
                if (correction.UpdateCooldown)
                {
                    _lastDriftCorrectionUtc = utcNow;
                }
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
            _audioPlayer.PlaybackSession.SeekCompleted -= OnAudioSeekCompleted;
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
        _audioPlayer.PlaybackSession.SeekCompleted += OnAudioSeekCompleted;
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

            string targetUrl = _audioUrl;
            if (!_isLive &&
                Uri.TryCreate(targetUrl, UriKind.Absolute, out Uri? uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                !targetUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                !targetUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                Task.Run(async () =>
                {
                    (MediaSource? dashSource, AdaptiveMediaSource? ams) = await TryCreateDashAudioSourceAsync(targetUrl).ConfigureAwait(false);
                    if (_isDisposed || gen != Volatile.Read(ref _generation))
                    {
                        dashSource?.Dispose();
                        ams?.Dispose();
                        return;
                    }

                    _dispatcher.InvokeAsync(() =>
                    {
                        if (_isDisposed || gen != Volatile.Read(ref _generation) || _isMuted || !string.Equals(_audioUrl, targetUrl, StringComparison.Ordinal))
                        {
                            dashSource?.Dispose();
                            ams?.Dispose();
                            return;
                        }

                        AttachAudioSource(targetUrl, dashSource ?? MediaSource.CreateFromUri(uri), ams);
                    }).FireAndForget("VideoBackdropAudioSync.AttachDashAudioSource");
                }).FireAndForget("VideoBackdropAudioSync.ProbeDashAudioSource");
                return;
            }

            AttachAudioSource(targetUrl, MediaSource.CreateFromUri(new Uri(targetUrl, UriKind.Absolute)), null);
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Warn("AudioSync", "OpenFail", $"source={VideoWallpaperLog.SummarizeUrl(_audioUrl)}", ex);
            ResetAudioState();
        }
    }

    private void AttachAudioSource(string url, MediaSource nextSource, AdaptiveMediaSource? nextAdaptiveSource)
    {
        try
        {
            MediaSource? previousSource = _currentAudioSource;
            AdaptiveMediaSource? previousAdaptive = _currentAdaptiveSource;
            string? previousUrl = _loadedAudioUrl;

            _currentAudioSource = nextSource;
            _currentAdaptiveSource = nextAdaptiveSource;
            _loadedAudioUrl = url;
            if (!string.Equals(previousUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                WinInetVideoCacheCleaner.Acquire(url);
            }
            _audioPlayer!.IsMuted = false;
            _audioPlayer.Volume = _volume;
            _audioPlayer.Source = nextSource;

            previousSource?.Dispose();
            previousAdaptive?.Dispose();
            if (!string.Equals(previousUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                WinInetVideoCacheCleaner.ReleaseAndEvict(previousUrl);
            }
        }
        catch (Exception ex)
        {
            nextSource.Dispose();
            nextAdaptiveSource?.Dispose();
            VideoWallpaperLog.Warn("AudioSync", "OpenFail", $"source={VideoWallpaperLog.SummarizeUrl(url)}", ex);
            ResetAudioState();
        }
    }

    internal static bool TryParseMp4Sidx(ReadOnlySpan<byte> data, out Mp4SidxInfo info)
    {
        info = default;
        int off = 0;
        while (off + 8 <= data.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(off, 4));
            if (size < 8) return false;
            ReadOnlySpan<byte> boxType = data.Slice(off + 4, 4);
            if (boxType.SequenceEqual("sidx"u8))
            {
                if (off == 0) return false;
                int sidxEnd = off + (int)size - 1;
                double? durationSeconds = null;
                if (sidxEnd < data.Length && size >= 32)
                {
                    byte version = data[off + 8];
                    uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(off + 16, 4));
                    int refCountOff = version == 0 ? off + 30 : off + 38;
                    int entriesOff = refCountOff + 2;
                    if (timescale > 0 && refCountOff + 2 <= sidxEnd + 1)
                    {
                        ushort refCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(refCountOff, 2));
                        if (entriesOff + refCount * 12 <= sidxEnd + 1)
                        {
                            ulong totalDuration = 0;
                            for (int i = 0; i < refCount; i++)
                            {
                                totalDuration += BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entriesOff + i * 12 + 4, 4));
                            }
                            if (totalDuration > 0)
                            {
                                durationSeconds = totalDuration / (double)timescale;
                            }
                        }
                    }
                }

                info = new Mp4SidxInfo(off - 1, off, sidxEnd, durationSeconds);
                return true;
            }

            if (off > int.MaxValue - (int)size) return false;
            off += (int)size;
        }

        return false;
    }

    internal static string BuildAudioDashMpd(string url, Mp4SidxInfo sidx)
    {
        string dur = sidx.DurationSeconds!.Value.ToString("0.###", CultureInfo.InvariantCulture);
        string escapedUrl = SecurityElement.Escape(url) ?? string.Empty;
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT{dur}S" profiles="urn:mpeg:dash:profile:isoff-on-demand:2011">
              <Period>
                <AdaptationSet mimeType="audio/mp4" segmentAlignment="true">
                  <Representation id="1" bandwidth="128000">
                    <BaseURL>{escapedUrl}</BaseURL>
                    <SegmentBase indexRange="{sidx.SidxStart}-{sidx.SidxEnd}">
                      <Initialization range="0-{sidx.InitEnd}" />
                    </SegmentBase>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
    }

    internal static async Task<(MediaSource? Source, AdaptiveMediaSource? Adaptive)> TryCreateDashAudioSourceAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(SidxProbeTimeout);
            byte[]? head = await FetchRangeBytesAsync(url, 0, SidxProbeInitialBytes - 1, cts.Token).ConfigureAwait(false);
            if (head == null || !TryParseMp4Sidx(head, out Mp4SidxInfo sidx))
            {
                return (null, null);
            }

            if (sidx.DurationSeconds is null && sidx.SidxEnd < SidxProbeMaxBytes)
            {
                byte[]? fullHead = await FetchRangeBytesAsync(url, 0, sidx.SidxEnd, cts.Token).ConfigureAwait(false);
                if (fullHead == null || !TryParseMp4Sidx(fullHead, out sidx) || sidx.DurationSeconds is null)
                {
                    return (null, null);
                }
            }

            if (sidx.DurationSeconds is not > 0)
            {
                return (null, null);
            }

            string mpd = BuildAudioDashMpd(url, sidx);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteString(mpd);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);

            AdaptiveMediaSourceCreationResult result = await AdaptiveMediaSource.CreateFromStreamAsync(
                stream,
                new Uri("https://localhost/audio.mpd"),
                "application/dash+xml");
            if (result.Status != AdaptiveMediaSourceCreationStatus.Success || result.MediaSource == null)
            {
                return (null, null);
            }

            MediaSource mediaSource = MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource);
            return (mediaSource, result.MediaSource);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "VideoBackdropAudioSync.TryCreateDashAudioSourceAsync");
            return (null, null);
        }
    }

    private static async Task<byte[]?> FetchRangeBytesAsync(string url, long from, long to, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(from, to);
        using HttpResponseMessage resp = await HttpHelper.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent)
        {
            return null;
        }
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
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
        Interlocked.Increment(ref _seekToken);
        ClearAudioSeek(resetBackoff: true);
        _isAudioOpened = false;
        _lastDriftCorrectionUtc = DateTime.MinValue;
        ResetVideoStallTracking();
        ResetPlaybackRate();
        ReleaseSource();
        SetVideoHold(false);
    }

    private void BeginAudioSeek(TimeSpan target, bool holdVideo, string logContext)
    {
        if (_audioPlayer == null || !_audioPlayer.PlaybackSession.CanSeek) return;

        TimeSpan clamped = target < TimeSpan.Zero ? TimeSpan.Zero : target;
        DateTime nowUtc = DateTime.UtcNow;
        Interlocked.Increment(ref _seekToken);
        _isAudioSeeking = true;
        _holdVideoForAudioSeek = holdVideo;
        _audioSeekStartedUtc = nowUtc;
        _audioSeekTarget = clamped;
        _lastDriftCorrectionUtc = nowUtc;

        try
        {
            _audioPlayer.PlaybackSession.Position = clamped;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, logContext);
            ClearAudioSeek(resetBackoff: false);
        }
    }

    private void ClearAudioSeek(bool resetBackoff)
    {
        _isAudioSeeking = false;
        _holdVideoForAudioSeek = false;
        _audioSeekStartedUtc = DateTime.MinValue;
        if (resetBackoff)
        {
            _nextDriftAllowedUtc = DateTime.MinValue;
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

        bool audioBusy = _isAudioOpening || _isAudioBuffering || (_isAudioSeeking && _holdVideoForAudioSeek);
        bool videoBusy = _isVideoBuffering || _isQualitySwapHold || (_isVideoBusy?.Invoke() ?? false);
        SetVideoHold(audioBusy && !videoBusy);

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

        if (_currentAdaptiveSource != null)
        {
            Safe.TryIgnore(() => _currentAdaptiveSource.Dispose(), "VideoBackdropAudioSync.DisposeAdaptiveSource");
            _currentAdaptiveSource = null;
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
                        BeginAudioSeek(
                            videoPos,
                            holdVideo: true,
                            forceSeek ? "VideoBackdropAudioSync.SeekOnUnmute" : "VideoBackdropAudioSync.InitialAlign");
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

    private void OnAudioSeekCompleted(MediaPlaybackSession sender, object args)
    {
        int gen = Volatile.Read(ref _generation);
        int seekToken = Volatile.Read(ref _seekToken);
        _dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed ||
                gen != Volatile.Read(ref _generation) ||
                seekToken != Volatile.Read(ref _seekToken) ||
                _audioUrl == null ||
                _isMuted ||
                !_isAudioSeeking)
            {
                return;
            }

            ClearAudioSeek(resetBackoff: true);
            _lastDriftCorrectionUtc = DateTime.UtcNow;
            SyncPlaybackState();
        }).FireAndForget("VideoBackdropAudioSync.OnAudioSeekCompleted");
    }
}
