using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MetroHub.Core.Services;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinHttpBaseProtocolFilter = Windows.Web.Http.Filters.HttpBaseProtocolFilter;
using WinHttpCacheReadBehavior = Windows.Web.Http.Filters.HttpCacheReadBehavior;
using WinHttpCacheWriteBehavior = Windows.Web.Http.Filters.HttpCacheWriteBehavior;
using WinHttpClient = Windows.Web.Http.HttpClient;
using WinHttpCookieUsageBehavior = Windows.Web.Http.Filters.HttpCookieUsageBehavior;

using MetroHub.Core.Media;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Media;

/// <summary>
/// Hosts hardware-decoded <see cref="MediaPlayer"/> video output in a <see cref="Windows.UI.Composition"/>
/// visual tree on a non-activating companion HWND positioned directly behind the owner window.
/// Isolates video swapchain updates in DWM off WPF's MIL render thread.
/// </summary>
internal sealed class CompositionVideoBackdropHost : IDisposable
{
    private const double MaxParallaxShiftDips = 90.0;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_SYSMENU = 0x00080000;
    private const int WS_EX_WINDOWEDGE = 0x00000100;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_NCHITTEST = 0x0084;
    private const int MA_NOACTIVATE = 3;
    private const int HTTRANSPARENT = -1;

    private static readonly Guid CompositorDesktopInteropIid = new("29E691FA-4567-4DCA-B319-D0F207EB6807");

    // WinRT requires one DispatcherQueue per STA UI thread for process/test lifetimes.
    [ThreadStatic]
    private static IntPtr s_threadDispatcherQueueControllerPtr;

    private readonly Window _ownerWindow;
    private readonly Action<string, string>? _onPlaybackFailed;

    private HwndSource? _ownerHwndSource;
    private IntPtr _ownerHookedHwnd;
    private HwndSource? _backdropHwndSource;
    private Compositor? _compositor;
    private DesktopWindowTarget? _desktopTarget;
    private ContainerVisual? _rootVisual;
    private SpriteVisual? _backgroundVisual;
    private SpriteVisual? _videoVisual;
    private SpriteVisual? _scrimVisual;
    private CompositionColorBrush? _backgroundBrush;
    private CompositionColorBrush? _scrimBrush;
    private MediaPlayer? _mediaPlayer;
    private MediaPlayerSurface? _mediaSurface;
    private CompositionSurfaceBrush? _surfaceBrush;
    private MediaSource? _currentMediaSource;
    private IDisposable? _currentStreamResource;
    private string? _loadedSourcePath;
    private bool _loadedUsesWinInetCache;
    private CancellationTokenSource? _sourceOpenCts;
    private bool _liveStreamPendingOpen;
    private bool _liveStreamFallbackUsed;
    private bool _isLiveSegmentStream;
    private LiveSegmentStitcher.LiveSequenceAnchor? _liveAnchor;
    private IReadOnlyDictionary<string, string>? _currentHttpHeaders;
    private string? _currentFileExtension;

    private int _pixelWidth;
    private int _pixelHeight;
    private double _dimOpacity = 0.5;
    private bool _parallaxEnabled;
    private double _parallaxRatio;
    private bool _isActive;
    private bool _isAudioOnly;
    private bool _usesNativeLoop;
    private bool _usesManualLoop;
    private bool _loopSuppressed;
    public Func<bool>? MediaEndedOverride { get; set; }
    private bool _isPausedByHost;
    private bool _isMuted;
    private double _volume = 1.0;
    private bool _isPausedByAudioGate;
    private bool _syncingPlacement;
    private bool _isDisposed;
    private int _loadGeneration;
    private long _sourceSetTimestamp;
    private static readonly TimeSpan VideoSeekTimeout = TimeSpan.FromSeconds(6);
    private bool _isSeeking;
    private long _seekStartedTimestamp;
    private int _seekToken;
    private long _bufferingStartedTimestamp;
    private TimeSpan _lastObservedPosition;
    private Action<TimeSpan>? _videoLooped;
    private bool _isLoopTrackingAttached;
    private CancellationTokenSource? _openWatchdogCts;
    private bool _hasModifiedOwnerStyles;
    private int _savedOwnerCaptionBits;
    private int _savedOwnerWindowEdgeBit;
    private double _lastBufferingProgress;

    public CompositionVideoBackdropHost(Window ownerWindow, Action<string, string>? onPlaybackFailed = null)
    {
        _ownerWindow = ownerWindow ?? throw new ArgumentNullException(nameof(ownerWindow));
        _onPlaybackFailed = onPlaybackFailed;
    }

    public bool IsActive => _isActive && !_isDisposed;
    public string? CurrentVideoPath { get; private set; }
    public TimeSpan LastPlaybackPosition { get; private set; }
    public uint LastNaturalWidth { get; private set; }
    public uint LastNaturalHeight { get; private set; }
    public string LastDurationText { get; private set; } = string.Empty;
    public bool LastCanSeek { get; private set; }
    public double LastOpenElapsedMs { get; private set; }
    private bool IsSeekInProgress =>
        _isSeeking &&
        _seekStartedTimestamp > 0 &&
        Stopwatch.GetElapsedTime(_seekStartedTimestamp) < VideoSeekTimeout;

    public bool IsOpeningOrBuffering =>
        _mediaPlayer?.PlaybackSession.PlaybackState is MediaPlaybackState.Opening or MediaPlaybackState.Buffering ||
        IsSeekInProgress;
    public double BufferingProgress => ReadBufferingProgress(_mediaPlayer?.PlaybackSession);
    public TimeSpan Position => _mediaPlayer?.PlaybackSession.Position ?? TimeSpan.Zero;
    public TimeSpan NaturalDuration => _mediaPlayer?.PlaybackSession.NaturalDuration ?? TimeSpan.Zero;
    public bool CanSeek => _mediaPlayer?.PlaybackSession.CanSeek ?? false;
    public bool IsPlaying => _mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    public event Action? VideoOpened;
    public event Action<bool>? BufferingStateChanged;
    public event Action<TimeSpan>? VideoLooped
    {
        add
        {
            _videoLooped += value;
            SyncLoopTrackingSubscription();
        }
        remove
        {
            _videoLooped -= value;
            SyncLoopTrackingSubscription();
        }
    }

    public bool TryShowVideo(
        string path,
        double dimOpacity,
        bool parallaxEnabled,
        double parallaxRatio,
        bool muted = false,
        bool startPaused = false,
        bool isLive = false,
        bool isAudioOnly = false,
        IReadOnlyDictionary<string, string>? httpHeaders = null,
        string? fileExtension = null,
        bool isLiveSegmentStream = false,
        LiveSegmentStitcher.LiveSequenceAnchor? liveAnchor = null)
    {
        if (_isDisposed || string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            EnsureInitialized();
            EnsureOwnerHook();
            bool useNativeLoop = ShouldUseNativeLooping(path, isLive, isAudioOnly);
            _usesNativeLoop = useNativeLoop;
            _usesManualLoop = !isLive && !useNativeLoop;
            if (_mediaPlayer != null)
            {
                _mediaPlayer.IsLoopingEnabled = useNativeLoop && !_loopSuppressed;
            }

            LastPlaybackPosition = TimeSpan.Zero;
            _dimOpacity = dimOpacity;
            _parallaxEnabled = parallaxEnabled;
            _parallaxRatio = Math.Clamp(parallaxRatio, 0.0, 1.0);
            UpdateScrimColor(_dimOpacity);
            SetMuted(muted);

            if (IsActive && _isAudioOnly == isAudioOnly && string.Equals(CurrentVideoPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _isPausedByHost = startPaused;
                if (!isAudioOnly)
                {
                    UpdateVisualLayout(updateSurfaceSize: true);
                }
                SyncPlacementAndVisibility();
                return true;
            }

            _loadGeneration++;
            int gen = _loadGeneration;
            CancelSourceOpen();
            ReleaseMediaSource();
            ClearSeekState();
            _sourceSetTimestamp = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _bufferingStartedTimestamp, 0);
            Volatile.Write(ref _lastBufferingProgress, 0.0);
            _lastObservedPosition = TimeSpan.Zero;
            _loadedSourcePath = path;
            CurrentVideoPath = path;
            _isActive = true;
            _isAudioOnly = isAudioOnly;
            _isPausedByHost = startPaused;
            _isLiveSegmentStream = isLiveSegmentStream;
            _liveAnchor = liveAnchor;
            _currentHttpHeaders = httpHeaders;
            _currentFileExtension = fileExtension;
            _liveStreamPendingOpen = false;
            _liveStreamFallbackUsed = false;

            if (_videoVisual != null)
            {
                _videoVisual.Opacity = 0f;
            }

            UpdateVisualLayout(updateSurfaceSize: true);

            bool useLiveStream = ShouldUseLiveSegmentStream(path, isLive, isAudioOnly, isLiveSegmentStream);
            bool useAdaptiveLive = ShouldUseAdaptiveLiveHls(path, isLive, isAudioOnly);
            bool useDashAudio = ShouldUseDashAudio(path, isLive, isAudioOnly, fileExtension);
            bool useRingBuffer = ShouldUseRingBuffer(path, isLive, isAudioOnly);

            if (useLiveStream || useAdaptiveLive || useDashAudio || useRingBuffer)
            {
                var cts = new CancellationTokenSource();
                _sourceOpenCts = cts;
                IReadOnlyDictionary<string, string>? forwardHeaders = IsLoopbackHttpUrl(path) ? null : httpHeaders;
                OpenHybridSourceAsync(gen, path, useLiveStream, useAdaptiveLive, useDashAudio, forwardHeaders, fileExtension, liveAnchor, cts)
                    .FireAndForget("CompositionVideoBackdropHost.OpenHybridSource");
                return true;
            }

            var uri = new Uri(path, UriKind.Absolute);
            AttachMediaSource(gen, MediaSource.CreateFromUri(uri), streamResource: null, path, usesWinInet: true);
            return true;
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "CompositionVideoBackdropHost.TryShowVideo", "CompHost", "Failed", $"c{_loadGeneration}  source={VideoWallpaperLog.SummarizeUrl(path)}");
            StopAndHide();
            CurrentVideoPath = null;
            return false;
        }
    }

    internal static bool ShouldUseLiveSegmentStream(string path, bool isLive, bool isAudioOnly, bool isLiveSegmentStream) =>
        isLive && !isAudioOnly && isLiveSegmentStream && IsHttpUrl(path) && !IsLoopbackHttpUrl(path);

    internal static bool ShouldUseAdaptiveLiveHls(string path, bool isLive, bool isAudioOnly) =>
        isLive && !isAudioOnly && IsHlsUrl(path) && IsHttpUrl(path);

    internal static bool ShouldUseDashAudio(string path, bool isLive, bool isAudioOnly, string? fileExtension) =>
        !isLive && isAudioOnly && !IsHlsUrl(path) && IsHttpUrl(path) &&
        (string.Equals(fileExtension, "m4a", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(fileExtension, "mp4", StringComparison.OrdinalIgnoreCase));

    internal static bool ShouldUseRingBuffer(string path, bool isLive, bool isAudioOnly) =>
        !isLive && !isAudioOnly && !IsHlsUrl(path) && IsHttpUrl(path);

    private static bool IsHttpUrl(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static bool IsLoopbackHttpUrl(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) && uri.IsLoopback;

    private void AttachMediaSource(
        int gen,
        MediaSource nextSource,
        IDisposable? streamResource,
        string path,
        bool usesWinInet)
    {
        if (usesWinInet)
        {
            WinInetVideoCacheCleaner.Acquire(path);
        }

        try
        {
            if (_mediaPlayer != null)
            {
                _mediaPlayer.Source = nextSource;
            }
        }
        catch
        {
            if (usesWinInet)
            {
                WinInetVideoCacheCleaner.ReleaseAndEvict(path);
            }
            throw;
        }

        MediaSource? previousSource = _currentMediaSource;
        IDisposable? previousStream = _currentStreamResource;
        _currentMediaSource = nextSource;
        _currentStreamResource = streamResource;
        _loadedSourcePath = path;
        _loadedUsesWinInetCache = usesWinInet;

        Safe.TryIgnore(() => previousSource?.Dispose(), "CompositionVideoBackdropHost.DisposePrevSource");
        Safe.TryIgnore(() => previousStream?.Dispose(), "CompositionVideoBackdropHost.DisposePrevStream");

        SyncPlacementAndVisibility();
        ArmOpenWatchdog(gen, path);
    }

    private async Task OpenHybridSourceAsync(
        int gen,
        string path,
        bool useLiveStream,
        bool useAdaptiveLive,
        bool useDashAudio,
        IReadOnlyDictionary<string, string>? headers,
        string? fileExtension,
        LiveSegmentStitcher.LiveSequenceAnchor? liveAnchor,
        CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        MediaSource? nextSource = null;
        IDisposable? streamResource = null;
        bool usesWinInet = false;
        bool openedLiveStream = false;
        bool transferred = false;

        try
        {
            try
            {
                if (useLiveStream)
                {
                    LiveSegmentStream? liveStream = await LiveSegmentStream
                        .TryOpenAsync(new Uri(path, UriKind.Absolute), headers, isMp4Audio: false, liveAnchor, ct)
                        .ConfigureAwait(false);
                    if (liveStream is not null)
                    {
                        nextSource = MediaSource.CreateFromStream(liveStream, liveStream.ContentType);
                        streamResource = liveStream;
                        openedLiveStream = true;
                        VideoWallpaperLog.Info("LiveStream", "Attach", $"c{gen}  direct RAM WebM stream");
                    }
                }
                else if (useAdaptiveLive)
                {
                    (nextSource, streamResource) = await TryOpenAdaptiveLiveAsync(path, headers, ct).ConfigureAwait(false);
                }
                else if (useDashAudio)
                {
                    (nextSource, streamResource) = await VideoBackdropAudioSync.TryCreateDashAudioSourceAsync(path).ConfigureAwait(false);
                }
                else
                {
                    HttpRingBufferStream? ring = await HttpRingBufferStream.TryOpenAsync(path, headers, ct).ConfigureAwait(false);
                    if (ring is not null)
                    {
                        nextSource = MediaSource.CreateFromStream(ring, ring.ContentType);
                        streamResource = ring;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "CompositionVideoBackdropHost.OpenHybridSourceAsync");
            }

            if (ct.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            if (nextSource is null)
            {
                var fallbackUri = new Uri(path, UriKind.Absolute);
                if (!useAdaptiveLive &&
                    (useLiveStream || OnlineVideoResolver.NeedsHeaderProxy(headers)) &&
                    !fallbackUri.IsLoopback)
                {
                    LocalMediaHeaderProxy.ProxyStreamLease lease =
                        LocalMediaHeaderProxy.Instance.Register(fallbackUri, headers, fileExtension, isLiveSegmentStream: useLiveStream, liveAnchor);
                    streamResource = lease;
                    nextSource = MediaSource.CreateFromUri(lease.LocalUri);
                }
                else
                {
                    nextSource = MediaSource.CreateFromUri(fallbackUri);
                    usesWinInet = true;
                }
            }

            await _ownerWindow.Dispatcher.InvokeAsync(() =>
            {
                if (_isDisposed || !_isActive || gen != _loadGeneration || ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    _liveStreamPendingOpen = openedLiveStream;
                    AttachMediaSource(gen, nextSource, streamResource, path, usesWinInet);
                    transferred = true;
                }
                catch (Exception ex)
                {
                    VideoWallpaperLog.Error(ex, "CompositionVideoBackdropHost.OpenHybridSourceAsync", "CompHost", "Failed", $"c{gen}  source={VideoWallpaperLog.SummarizeUrl(path)}");
                    StopAndHide();
                }
            });
        }
        finally
        {
            if (!transferred)
            {
                Safe.TryIgnore(() => nextSource?.Dispose(), "CompositionVideoBackdropHost.DisposeUnattachedSource");
                Safe.TryIgnore(() => streamResource?.Dispose(), "CompositionVideoBackdropHost.DisposeUnattachedStream");
            }

            if (ReferenceEquals(_sourceOpenCts, cts))
            {
                _sourceOpenCts = null;
            }
            cts.Dispose();
        }
    }

    private sealed class AdaptiveClientResource(WinHttpClient client, WinHttpBaseProtocolFilter filter) : IDisposable
    {
        public void Dispose()
        {
            Safe.TryIgnore(client.Dispose, "CompositionVideoBackdropHost.DisposeAdaptiveClient");
            Safe.TryIgnore(filter.Dispose, "CompositionVideoBackdropHost.DisposeAdaptiveFilter");
        }
    }

    private static async Task<(MediaSource? Source, IDisposable? Resource)> TryOpenAdaptiveLiveAsync(
        string path,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        var filter = new WinHttpBaseProtocolFilter();
        filter.CacheControl.WriteBehavior = WinHttpCacheWriteBehavior.NoCache;
        filter.CacheControl.ReadBehavior = WinHttpCacheReadBehavior.MostRecent;
        if (headers is not null && headers.ContainsKey("Cookie"))
        {
            filter.CookieUsageBehavior = WinHttpCookieUsageBehavior.NoCookies;
        }
        var client = new WinHttpClient(filter);
        var resource = new AdaptiveClientResource(client, filter);
        try
        {
            if (headers is not null)
            {
                foreach (KeyValuePair<string, string> kv in headers)
                {
                    if (!HttpRingBufferStream.ShouldSkipHeader(kv.Key))
                    {
                        client.DefaultRequestHeaders.TryAppendWithoutValidation(kv.Key, kv.Value);
                    }
                }
            }

            AdaptiveMediaSourceCreationResult result = await AdaptiveMediaSource
                .CreateFromUriAsync(new Uri(path, UriKind.Absolute), client)
                .AsTask(ct)
                .ConfigureAwait(false);

            if (result.Status != AdaptiveMediaSourceCreationStatus.Success || result.MediaSource is null)
            {
                resource.Dispose();
                return (null, null);
            }

            return (MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource), resource);
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    private void CancelSourceOpen()
    {
        CancellationTokenSource? cts = _sourceOpenCts;
        _sourceOpenCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public void SetDimOpacity(double opacity)
    {
        if (_isDisposed) return;
        _dimOpacity = opacity;
        UpdateScrimColor(opacity);
    }

    public void SetParallax(bool enabled, double ratio)
    {
        if (_isDisposed) return;
        bool enableChanged = _parallaxEnabled != enabled;
        _parallaxEnabled = enabled;
        _parallaxRatio = Math.Clamp(ratio, 0.0, 1.0);

        if (_isActive)
        {
            UpdateVisualLayout(updateSurfaceSize: enableChanged);
        }
    }

    public void SetMuted(bool muted)
    {
        if (_isDisposed) return;
        _isMuted = muted;
        if (_mediaPlayer != null)
        {
            _mediaPlayer.IsMuted = muted;
            _mediaPlayer.Volume = muted ? 0.0 : _volume;
        }
    }

    public void SetVolume(double volume)
    {
        if (_isDisposed) return;
        _volume = Math.Clamp(volume, 0.0, 1.0);
        if (_mediaPlayer != null && !_isMuted)
        {
            _mediaPlayer.Volume = _volume;
        }
    }

    public TimeSpan? Seek(TimeSpan position)
    {
        if (_isDisposed || _mediaPlayer == null) return null;
        MediaPlaybackSession session = _mediaPlayer.PlaybackSession;
        if (!session.CanSeek) return null;

        TimeSpan target = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        TimeSpan duration = session.NaturalDuration;
        if (duration > TimeSpan.Zero && duration < TimeSpan.FromDays(1) && target > duration)
        {
            target = duration;
        }

        Interlocked.Increment(ref _seekToken);
        _isSeeking = true;
        Interlocked.Exchange(ref _seekStartedTimestamp, Stopwatch.GetTimestamp());
        _lastObservedPosition = target;
        BufferingStateChanged?.Invoke(true);
        try
        {
            session.Position = target;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "CompositionVideoBackdropHost.Seek");
            ClearSeekState();
            BufferingStateChanged?.Invoke(IsOpeningOrBuffering);
        }
        return target;
    }

    public void SetAudioBufferingHold(bool hold)
    {
        if (_isDisposed || _isPausedByAudioGate == hold) return;
        _isPausedByAudioGate = hold;
        if (_isActive)
        {
            IntPtr ownerHwnd = GetOwnerHwnd();
            bool ownerVisible = ownerHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(ownerHwnd);
            TrySetPlaybackState(play: !_isPausedByHost && !_isPausedByAudioGate && ownerVisible);
        }
    }

    public void Pause(bool hideWindow = true)
    {
        if (_isDisposed) return;
        _isPausedByHost = true;
        TrySetPlaybackState(play: false);
        if (hideWindow)
        {
            HideBackdropWindow();
        }
    }

    public void Resume()
    {
        if (_isDisposed || !_isActive) return;
        _isPausedByHost = false;
        SyncPlacementAndVisibility();
    }

    public void SyncPlacementAndVisibility()
    {
        if (_isDisposed || _syncingPlacement) return;
        IntPtr backdropHwnd = GetBackdropHwnd();
        if (backdropHwnd == IntPtr.Zero) return;

        EnsureOwnerHook();
        IntPtr ownerHwnd = GetOwnerHwnd();
        bool ownerVisible = _isActive && ownerHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(ownerHwnd);

        _syncingPlacement = true;
        try
        {
            if (_isAudioOnly)
            {
                // Keep the companion video HWND hidden for audio-only tracks and keep playing even when MainWindow hides.
                HideBackdropWindow();
                TrySetPlaybackState(play: !_isPausedByHost && !_isPausedByAudioGate);
                return;
            }

            if (!ownerVisible)
            {
                HideBackdropWindow();
                TrySetPlaybackState(play: false);
                return;
            }

            if (!NativeMethods.GetWindowRect(ownerHwnd, out NativeMethods.RECT rect)) return;

            int width = Math.Max(1, rect.Width);
            int height = Math.Max(1, rect.Height);
            bool sizeChanged = width != _pixelWidth || height != _pixelHeight;
            _pixelWidth = width;
            _pixelHeight = height;

            if (sizeChanged)
            {
                UpdateVisualLayout(updateSurfaceSize: true);
            }

            EnsureOwnerGlassCompatible(ownerHwnd);
            ApplyWindowPlacementBehindOwner(backdropHwnd, ownerHwnd, rect.Left, rect.Top, width, height);
            TrySetPlaybackState(play: !_isPausedByHost && !_isPausedByAudioGate);
        }
        finally
        {
            _syncingPlacement = false;
        }
    }

    public void StopAndHide()
    {
        _loadGeneration++;
        _isActive = false;
        _isAudioOnly = false;
        _usesManualLoop = false;
        _isPausedByHost = false;
        _isPausedByAudioGate = false;
        _isLiveSegmentStream = false;
        _liveStreamPendingOpen = false;
        _liveStreamFallbackUsed = false;
        _liveAnchor = null;
        _currentHttpHeaders = null;
        _currentFileExtension = null;
        _lastObservedPosition = TimeSpan.Zero;
        LastPlaybackPosition = TimeSpan.Zero;
        CurrentVideoPath = null;
        CancelOpenWatchdog();
        CancelSourceOpen();
        HideBackdropWindow();
        ReleaseMediaSource();
        RestoreOwnerGlassStyles();
    }

    internal static bool IsHlsUrl(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (Uri.TryCreate(path, UriKind.Absolute, out Uri? uri)
            ? uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            : path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase));

    internal static bool ShouldUseNativeLooping(string? path, bool isLive, bool isAudioOnly)
    {
        // Media Foundation's native looping skips leading segments on fMP4 HLS VOD streams (e.g. SoundCloud).
        return !isLive && !isAudioOnly && !string.IsNullOrWhiteSpace(path) && !IsHlsUrl(path);
    }

    internal static Windows.UI.Color ComputeScrimColor(double opacity)
    {
        if (opacity <= 0.01)
        {
            return Windows.UI.Color.FromArgb(0, 0, 0, 0);
        }

        double dim = Math.Clamp(opacity, 0.0, 0.95);
        byte alpha = (byte)(255 * dim);
        return Windows.UI.Color.FromArgb(alpha, 0, 0, 0);
    }

    internal static Windows.Foundation.Size ComputeSurfaceSize(uint naturalWidth, uint naturalHeight, double targetWidth, double targetHeight)
    {
        double clampedW = Math.Max(1.0, targetWidth);
        double clampedH = Math.Max(1.0, targetHeight);
        if (naturalWidth == 0 || naturalHeight == 0)
        {
            return new Windows.Foundation.Size(clampedW, clampedH);
        }

        // Preserve exact video aspect ratio inside MediaPlayerSurface so MF never bakes black bars;
        // downscale oversized sources (e.g. 4K -> 1080p cover) so DWM samples fewer pixels.
        double coverScale = Math.Min(1.0, Math.Max(clampedW / naturalWidth, clampedH / naturalHeight));
        return new Windows.Foundation.Size(
            Math.Max(1.0, Math.Round(naturalWidth * coverScale)),
            Math.Max(1.0, Math.Round(naturalHeight * coverScale)));
    }

    private void EnsureInitialized()
    {
        if (_compositor != null && _mediaPlayer != null && GetBackdropHwnd() != IntPtr.Zero)
        {
            return;
        }

        EnsureDispatcherQueue();

        var param = new HwndSourceParameters("MetroHubCompositionVideoBackdrop")
        {
            WindowStyle = WS_POPUP | WS_CLIPSIBLINGS,
            ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW
                | NativeMethods.WS_EX_NOACTIVATE
                | NativeMethods.WS_EX_TRANSPARENT
                | NativeMethods.WS_EX_NOREDIRECTIONBITMAP,
            UsesPerPixelOpacity = false,
            AcquireHwndFocusInMenuMode = false,
            ParentWindow = IntPtr.Zero,
            PositionX = 0,
            PositionY = 0,
            Width = 1,
            Height = 1
        };

        _backdropHwndSource = new HwndSource(param);
        _backdropHwndSource.AddHook(OnBackdropWndProc);
        IntPtr backdropHwnd = _backdropHwndSource.Handle;
        ConfigureBackdropDwmAttributes(backdropHwnd);
        HideBackdropWindow();

        _compositor = new Compositor();
        _desktopTarget = CreateDesktopWindowTarget(_compositor, backdropHwnd);

        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.RelativeSizeAdjustment = Vector2.One;
        _desktopTarget.Root = _rootVisual;

        _backgroundBrush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
        _backgroundVisual = _compositor.CreateSpriteVisual();
        _backgroundVisual.RelativeSizeAdjustment = Vector2.One;
        _backgroundVisual.Brush = _backgroundBrush;

        _mediaPlayer = new MediaPlayer
        {
            IsLoopingEnabled = false,
            IsMuted = _isMuted,
            Volume = _isMuted ? 0.0 : _volume,
            AutoPlay = false
        };
        _mediaPlayer.CommandManager.IsEnabled = false;
        _mediaPlayer.MediaOpened += OnMediaPlayerOpened;
        _mediaPlayer.MediaEnded += OnMediaPlayerEnded;
        _mediaPlayer.MediaFailed += OnMediaPlayerFailed;
        _mediaPlayer.PlaybackSession.BufferingStarted += OnBufferingStarted;
        _mediaPlayer.PlaybackSession.BufferingEnded += OnBufferingEnded;
        _mediaPlayer.PlaybackSession.BufferingProgressChanged += OnBufferingProgressChanged;
        _mediaPlayer.PlaybackSession.SeekCompleted += OnSeekCompleted;
        SyncLoopTrackingSubscription();

        _mediaPlayer.SetSurfaceSize(new Windows.Foundation.Size(Math.Max(1, _pixelWidth), Math.Max(1, _pixelHeight)));
        _mediaSurface = _mediaPlayer.GetSurface(_compositor);
        _surfaceBrush = _compositor.CreateSurfaceBrush(_mediaSurface.CompositionSurface);
        _surfaceBrush.Stretch = CompositionStretch.UniformToFill;
        _surfaceBrush.HorizontalAlignmentRatio = 0.5f;
        _surfaceBrush.VerticalAlignmentRatio = 0.5f;

        _videoVisual = _compositor.CreateSpriteVisual();
        _videoVisual.Brush = _surfaceBrush;
        _videoVisual.Opacity = 0f;

        _scrimBrush = _compositor.CreateColorBrush(ComputeScrimColor(_dimOpacity));
        _scrimVisual = _compositor.CreateSpriteVisual();
        _scrimVisual.RelativeSizeAdjustment = Vector2.One;
        _scrimVisual.Brush = _scrimBrush;

        _rootVisual.Children.InsertAtTop(_backgroundVisual);
        _rootVisual.Children.InsertAtTop(_videoVisual);
        _rootVisual.Children.InsertAtTop(_scrimVisual);
        VideoWallpaperLog.Info("CompHost", "Init", $"hwnd=0x{backdropHwnd.ToInt64():X}  dpi={GetDpiScaleY():0.00}");
    }

    private void EnsureOwnerHook()
    {
        IntPtr ownerHwnd = GetOwnerHwnd();
        if (ownerHwnd == IntPtr.Zero || ownerHwnd == _ownerHookedHwnd) return;

        EnsureOwnerGlassCompatible(ownerHwnd);
        _ownerHwndSource?.RemoveHook(OnOwnerWndProc);
        _ownerHwndSource = HwndSource.FromHwnd(ownerHwnd);
        if (_ownerHwndSource != null)
        {
            _ownerHwndSource.AddHook(OnOwnerWndProc);
            _ownerHookedHwnd = ownerHwnd;
        }
    }

    private IntPtr GetOwnerHwnd() => new WindowInteropHelper(_ownerWindow).Handle;

    private IntPtr GetBackdropHwnd() => _backdropHwndSource?.Handle ?? IntPtr.Zero;

    private double GetDpiScaleY()
    {
        try
        {
            DpiScale dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_ownerWindow);
            return dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "CompositionVideoBackdropHost.GetDpiScaleY");
            return 1.0;
        }
    }

    private void UpdateScrimColor(double opacity)
    {
        if (_scrimBrush != null)
        {
            _scrimBrush.Color = ComputeScrimColor(opacity);
        }
    }

    private void UpdateVisualLayout(bool updateSurfaceSize)
    {
        if (_videoVisual == null || _pixelWidth <= 0 || _pixelHeight <= 0) return;

        double dpiY = GetDpiScaleY();
        float extraBottomPx = _parallaxEnabled ? (float)(MaxParallaxShiftDips * dpiY) : 0f;
        float shiftPx = _parallaxEnabled ? (float)(-_parallaxRatio * MaxParallaxShiftDips * dpiY) : 0f;

        _videoVisual.Size = new Vector2(_pixelWidth, _pixelHeight + extraBottomPx);
        _videoVisual.Offset = new Vector3(0f, shiftPx, 0f);

        if (updateSurfaceSize && _mediaPlayer != null)
        {
            var surfaceSize = ComputeSurfaceSize(
                _mediaPlayer.PlaybackSession.NaturalVideoWidth,
                _mediaPlayer.PlaybackSession.NaturalVideoHeight,
                _pixelWidth,
                _pixelHeight + extraBottomPx);
            _mediaPlayer.SetSurfaceSize(surfaceSize);
        }
    }

    private void TrySetPlaybackState(bool play)
    {
        if (_mediaPlayer == null) return;
        try
        {
            if (play)
            {
                if (_mediaPlayer.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
                {
                    _mediaPlayer.Play();
                }
            }
            else if (_mediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                _mediaPlayer.Pause();
            }
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Warn("CompHost", "PlayState", $"c{_loadGeneration}  play={play} failed", ex);
        }
    }

    private void HideAndPause()
    {
        _isActive = false;
        _isPausedByAudioGate = false;
        _lastObservedPosition = TimeSpan.Zero;
        CancelOpenWatchdog();
        TrySetPlaybackState(play: false);
        HideBackdropWindow();
    }

    private void HideBackdropWindow()
    {
        IntPtr backdropHwnd = GetBackdropHwnd();
        if (backdropHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(backdropHwnd))
        {
            NativeMethods.SetWindowPos(
                backdropHwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_HIDEWINDOW);
        }
    }

    private void EnsureOwnerGlassCompatible(IntPtr ownerHwnd)
    {
        int style = NativeMethods.GetWindowLong(ownerHwnd, NativeMethods.GWL_STYLE);
        int exStyle = NativeMethods.GetWindowLong(ownerHwnd, NativeMethods.GWL_EXSTYLE);
        if ((style & WS_CAPTION) == 0 && (exStyle & WS_EX_WINDOWEDGE) == 0)
        {
            return;
        }

        if (!_hasModifiedOwnerStyles)
        {
            _savedOwnerCaptionBits = style & (WS_CAPTION | WS_SYSMENU);
            _savedOwnerWindowEdgeBit = exStyle & WS_EX_WINDOWEDGE;
            _hasModifiedOwnerStyles = true;
        }

        // FluentWindow/WindowChrome keeps WS_CAPTION and WS_EX_WINDOWEDGE set, which causes
        // DWM to paint an opaque black client background under DWMSBT_NONE over behind-window surfaces.
        if ((style & WS_CAPTION) != 0)
        {
            _ = NativeMethods.SetWindowLong(ownerHwnd, NativeMethods.GWL_STYLE, (style & ~WS_CAPTION) | WS_SYSMENU);
        }

        if ((exStyle & WS_EX_WINDOWEDGE) != 0)
        {
            _ = NativeMethods.SetWindowLong(ownerHwnd, NativeMethods.GWL_EXSTYLE, exStyle & ~WS_EX_WINDOWEDGE);
        }

        NativeMethods.SetWindowPos(
            ownerHwnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    private void RestoreOwnerGlassStyles()
    {
        if (!_hasModifiedOwnerStyles)
        {
            return;
        }

        _hasModifiedOwnerStyles = false;
        IntPtr ownerHwnd = GetOwnerHwnd();
        if (ownerHwnd == IntPtr.Zero || !NativeMethods.IsWindow(ownerHwnd))
        {
            return;
        }

        int style = NativeMethods.GetWindowLong(ownerHwnd, NativeMethods.GWL_STYLE);
        int restoredStyle = (style & ~(WS_CAPTION | WS_SYSMENU)) | _savedOwnerCaptionBits;
        if (restoredStyle != style)
        {
            _ = NativeMethods.SetWindowLong(ownerHwnd, NativeMethods.GWL_STYLE, restoredStyle);
        }

        int exStyle = NativeMethods.GetWindowLong(ownerHwnd, NativeMethods.GWL_EXSTYLE);
        int restoredExStyle = (exStyle & ~WS_EX_WINDOWEDGE) | _savedOwnerWindowEdgeBit;
        if (restoredExStyle != exStyle)
        {
            _ = NativeMethods.SetWindowLong(ownerHwnd, NativeMethods.GWL_EXSTYLE, restoredExStyle);
        }

        NativeMethods.SetWindowPos(
            ownerHwnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    private static void ApplyWindowPlacementBehindOwner(IntPtr backdropHwnd, IntPtr ownerHwnd, int x, int y, int width, int height)
    {
        bool ownerTopmost = (NativeMethods.GetWindowLong(ownerHwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0;
        bool backdropTopmost = (NativeMethods.GetWindowLong(backdropHwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0;
        if (ownerTopmost != backdropTopmost)
        {
            NativeMethods.SetWindowPos(
                backdropHwnd,
                ownerTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        bool isVisible = NativeMethods.IsWindowVisible(backdropHwnd);
        bool rectMatches = NativeMethods.GetWindowRect(backdropHwnd, out NativeMethods.RECT currentRect)
            && currentRect.Left == x
            && currentRect.Top == y
            && currentRect.Width == width
            && currentRect.Height == height;
        bool zOrderMatches = NativeMethods.GetWindow(backdropHwnd, NativeMethods.GW_HWNDPREV) == ownerHwnd;

        if (isVisible && rectMatches && zOrderMatches)
        {
            return;
        }

        uint flags = NativeMethods.SWP_NOACTIVATE;
        if (!isVisible)
        {
            flags |= NativeMethods.SWP_SHOWWINDOW;
        }

        NativeMethods.SetWindowPos(backdropHwnd, ownerHwnd, x, y, width, height, flags);
    }

    private static void ConfigureBackdropDwmAttributes(IntPtr hwnd)
    {
        try
        {
            int disableTransitions = 1;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

            int cornerPref = NativeMethods.DWMWCP_DONOTROUND;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            int noBorder = NativeMethods.DWMWA_COLOR_NONE;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "CompositionVideoBackdropHost.ConfigureBackdropDwmAttributes");
        }
    }

    private void OnMediaPlayerOpened(MediaPlayer sender, object args)
    {
        int gen = _loadGeneration;
        uint naturalW = sender.PlaybackSession.NaturalVideoWidth;
        uint naturalH = sender.PlaybackSession.NaturalVideoHeight;
        TimeSpan dur = sender.PlaybackSession.NaturalDuration;
        bool canSeek = sender.PlaybackSession.CanSeek;
        string durText = (!canSeek || dur <= TimeSpan.Zero || dur >= TimeSpan.FromDays(1))
            ? "live"
            : dur.ToString(dur.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);
        double elapsedMs = _sourceSetTimestamp > 0
            ? Stopwatch.GetElapsedTime(_sourceSetTimestamp).TotalMilliseconds
            : 0.0;
        Volatile.Write(ref _lastBufferingProgress, 1.0);

        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            CancelOpenWatchdog();
            if (_isDisposed || !_isActive || gen != _loadGeneration || _videoVisual == null || _compositor == null)
            {
                return;
            }

            UpdateVisualLayout(updateSurfaceSize: true);

            IntPtr ownerHwnd = GetOwnerHwnd();
            bool ownerVisible = ownerHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(ownerHwnd);
            if (_isAudioOnly)
            {
                if (_isPausedByHost || _isPausedByAudioGate)
                {
                    TrySetPlaybackState(play: false);
                }
            }
            else
            {
                if (_isPausedByHost || _isPausedByAudioGate || !ownerVisible)
                {
                    TrySetPlaybackState(play: false);
                }

                _videoVisual.Opacity = 1f;
                var fadeIn = _compositor.CreateScalarKeyFrameAnimation();
                fadeIn.Duration = TimeSpan.FromMilliseconds(250);
                fadeIn.InsertKeyFrame(0f, 0f);
                fadeIn.InsertKeyFrame(1f, 1f);
                _videoVisual.StartAnimation("Opacity", fadeIn);
            }
            LastNaturalWidth = naturalW;
            LastNaturalHeight = naturalH;
            LastDurationText = durText;
            LastCanSeek = canSeek;
            LastOpenElapsedMs = elapsedMs;
            if (_liveStreamPendingOpen)
            {
                _liveStreamPendingOpen = false;
                VideoWallpaperLog.Info("LiveStream", "Opened", $"c{gen}  {naturalW}x{naturalH}  {elapsedMs:0}ms  0 disk cache");
            }
            VideoOpened?.Invoke();
        }).FireAndForget("CompositionVideoBackdropHost.OnMediaPlayerOpened");
    }

    private void OnBufferingStarted(MediaPlaybackSession sender, object args)
    {
        Interlocked.Exchange(ref _bufferingStartedTimestamp, Stopwatch.GetTimestamp());
        int gen = _loadGeneration;
        Volatile.Write(ref _lastBufferingProgress, 0.0);
        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (!_isDisposed && _isActive && gen == _loadGeneration)
            {
                BufferingStateChanged?.Invoke(true);
            }
        }).FireAndForget("CompositionVideoBackdropHost.OnBufferingStarted");
    }

    private void OnBufferingEnded(MediaPlaybackSession sender, object args)
    {
        long startedAt = Interlocked.Exchange(ref _bufferingStartedTimestamp, 0);
        double stallMs = startedAt > 0 ? Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds : 0.0;
        if (stallMs >= 250.0)
        {
            VideoWallpaperLog.Warn("Playback", "Stall", $"Buffered for {stallMs:0} ms");
        }
        int gen = _loadGeneration;
        Volatile.Write(ref _lastBufferingProgress, 1.0);
        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (!_isDisposed && _isActive && gen == _loadGeneration)
            {
                BufferingStateChanged?.Invoke(IsSeekInProgress);
            }
        }).FireAndForget("CompositionVideoBackdropHost.OnBufferingEnded");
    }

    private void ClearSeekState()
    {
        Interlocked.Increment(ref _seekToken);
        _isSeeking = false;
        Interlocked.Exchange(ref _seekStartedTimestamp, 0);
    }

    private void OnSeekCompleted(MediaPlaybackSession sender, object args)
    {
        int gen = _loadGeneration;
        int seekToken = Volatile.Read(ref _seekToken);
        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || !_isActive || gen != _loadGeneration || seekToken != Volatile.Read(ref _seekToken) || !_isSeeking)
            {
                return;
            }

            ClearSeekState();
            BufferingStateChanged?.Invoke(IsOpeningOrBuffering);
        }).FireAndForget("CompositionVideoBackdropHost.OnSeekCompleted");
    }

    private void OnBufferingProgressChanged(MediaPlaybackSession sender, object args)
    {
        try
        {
            Volatile.Write(ref _lastBufferingProgress, sender.BufferingProgress);
        }
        catch (Exception ex) when (ex is InvalidCastException or COMException)
        {
            Safe.Ignore(ex, "CompositionVideoBackdropHost.OnBufferingProgressChanged");
        }
    }

    private double ReadBufferingProgress(MediaPlaybackSession? session)
    {
        if (session == null) return 0.0;

        try
        {
            double progress = session.BufferingProgress;
            Volatile.Write(ref _lastBufferingProgress, progress);
            return progress;
        }
        catch (Exception ex) when (ex is InvalidCastException or COMException)
        {
            Safe.Ignore(ex, "CompositionVideoBackdropHost.BufferingProgress");
            double cached = Volatile.Read(ref _lastBufferingProgress);
            if (cached > 0.0) return cached;

            return Safe.Try(
                () => session.PlaybackState is MediaPlaybackState.Opening or MediaPlaybackState.Buffering ? 0.0 : 1.0,
                fallback: 1.0,
                "CompositionVideoBackdropHost.BufferingFallback");
        }
    }

    private void SyncLoopTrackingSubscription()
    {
        if (_mediaPlayer == null) return;
        bool shouldAttach = !_isDisposed && _videoLooped != null;
        if (shouldAttach == _isLoopTrackingAttached) return;

        _isLoopTrackingAttached = shouldAttach;
        if (shouldAttach)
        {
            _lastObservedPosition = TimeSpan.Zero;
            _mediaPlayer.PlaybackSession.PositionChanged += OnPositionChanged;
        }
        else
        {
            _mediaPlayer.PlaybackSession.PositionChanged -= OnPositionChanged;
            _lastObservedPosition = TimeSpan.Zero;
        }
    }

    private void OnPositionChanged(MediaPlaybackSession sender, object args)
    {
        if (_videoLooped == null) return;
        int gen = _loadGeneration;
        TimeSpan pos = sender.Position;
        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || !_isActive || gen != _loadGeneration || _videoLooped == null) return;
            TimeSpan prev = _lastObservedPosition;
            _lastObservedPosition = pos;
            if (prev > TimeSpan.FromSeconds(2) && pos + TimeSpan.FromSeconds(1) < prev)
            {
                _videoLooped?.Invoke(pos);
            }
        }).FireAndForget("CompositionVideoBackdropHost.OnPositionChanged");
    }

    public void SetLoopSuppressed(bool suppressed)
    {
        _loopSuppressed = suppressed;
        if (_mediaPlayer != null && _isActive)
        {
            _mediaPlayer.IsLoopingEnabled = _usesNativeLoop && !suppressed;
        }
    }

    private void OnMediaPlayerEnded(MediaPlayer sender, object args)
    {
        int gen = _loadGeneration;
        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed || !_isActive || gen != _loadGeneration ||
                _isPausedByHost || _isPausedByAudioGate || _mediaPlayer == null)
            {
                return;
            }

            if (_loopSuppressed && MediaEndedOverride?.Invoke() == true)
            {
                return;
            }

            if (!_usesManualLoop && !(_loopSuppressed && _usesNativeLoop))
            {
                return;
            }

            Safe.TryIgnore(() =>
            {
                _mediaPlayer.PlaybackSession.Position = TimeSpan.Zero;
                _mediaPlayer.Play();
            }, "CompositionVideoBackdropHost.ManualLoopReplay");
            _videoLooped?.Invoke(TimeSpan.Zero);
        }).FireAndForget("CompositionVideoBackdropHost.OnMediaPlayerEnded");
    }

    private void OnMediaPlayerFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        int gen = _loadGeneration;
        double elapsedMs = _sourceSetTimestamp > 0
            ? Stopwatch.GetElapsedTime(_sourceSetTimestamp).TotalMilliseconds
            : 0.0;
        Volatile.Write(ref _lastBufferingProgress, 1.0);
        double bufPct = ReadBufferingProgress(sender.PlaybackSession) * 100.0;
        string hrText = args.ExtendedErrorCode is { } ext ? $"0x{ext.HResult:X8}" : "none";
        string rawMessage = args.ErrorMessage ?? args.ExtendedErrorCode?.Message ?? "MediaPlayer failed";
        string errorMessage = $"{args.Error} (hr={hrText}, {elapsedMs:0}ms, buf={bufPct:0}%): {rawMessage}";

        _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            CancelOpenWatchdog();
            if (_isDisposed || gen != _loadGeneration)
            {
                VideoWallpaperLog.Info("Playback", "Ignored", $"c{gen} MediaFailed ignored (disposed={_isDisposed}  currentGen={_loadGeneration})  {errorMessage}");
                return;
            }
            string failedPath = CurrentVideoPath ?? string.Empty;
            if (_liveStreamPendingOpen && !_liveStreamFallbackUsed && _isLiveSegmentStream &&
                Uri.TryCreate(failedPath, UriKind.Absolute, out Uri? fallbackUri))
            {
                _liveStreamPendingOpen = false;
                _liveStreamFallbackUsed = true;
                VideoWallpaperLog.Warn("LiveStream", "Fallback", $"c{gen}  falling back to proxy  {errorMessage}");
                int retryGen = ++_loadGeneration;
                ReleaseMediaSource();
                LocalMediaHeaderProxy.ProxyStreamLease lease =
                    LocalMediaHeaderProxy.Instance.Register(fallbackUri, _currentHttpHeaders, _currentFileExtension, isLiveSegmentStream: true, _liveAnchor);
                AttachMediaSource(retryGen, MediaSource.CreateFromUri(lease.LocalUri), lease, failedPath, usesWinInet: false);
                return;
            }
            TimeSpan failedPos = CanSeek ? Position : TimeSpan.Zero;
            StopAndHide();
            LastPlaybackPosition = failedPos;
            _onPlaybackFailed?.Invoke(failedPath, errorMessage);
        }).FireAndForget("CompositionVideoBackdropHost.OnMediaPlayerFailed");
    }

    private IntPtr OnOwnerWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGED && _isActive && !_isDisposed)
        {
            SyncPlacementAndVisibility();
        }
        return IntPtr.Zero;
    }

    private static IntPtr OnBackdropWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            case WM_NCHITTEST:
                handled = true;
                return new IntPtr(HTTRANSPARENT);
            case WM_ERASEBKGND:
                handled = true;
                return new IntPtr(1);
            default:
                return IntPtr.Zero;
        }
    }

    private static void EnsureDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null)
        {
            return;
        }

        var options = new NativeMethods.DISPATCHERQUEUEOPTIONS
        {
            dwSize = Marshal.SizeOf<NativeMethods.DISPATCHERQUEUEOPTIONS>(),
            threadType = 2,    // DQTYPE_THREAD_CURRENT
            apartmentType = 2  // DQTAT_COM_STA
        };
        int hr = NativeMethods.CreateDispatcherQueueController(options, out IntPtr controllerPtr);
        Marshal.ThrowExceptionForHR(hr);
        s_threadDispatcherQueueControllerPtr = controllerPtr;
    }

    private static DesktopWindowTarget CreateDesktopWindowTarget(Compositor compositor, IntPtr hwnd)
    {
        Guid desktopInteropIid = CompositorDesktopInteropIid;
        IntPtr compositorPtr = ((WinRT.IWinRTObject)compositor).NativeObject.ThisPtr;
        int hr = Marshal.QueryInterface(compositorPtr, in desktopInteropIid, out IntPtr interopPtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            unsafe
            {
                void** vtable = *(void***)interopPtr;
                var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)vtable[3];
                IntPtr targetPtr = IntPtr.Zero;
                hr = createTarget(interopPtr, hwnd, 0, &targetPtr);
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    return DesktopWindowTarget.FromAbi(targetPtr);
                }
                finally
                {
                    if (targetPtr != IntPtr.Zero)
                    {
                        Marshal.Release(targetPtr);
                    }
                }
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    private void ReleaseMediaSource()
    {
        CancelSourceOpen();
        string? releasedPath = _loadedSourcePath;
        bool releasedUsesWinInet = _loadedUsesWinInetCache;
        _loadedSourcePath = null;
        _loadedUsesWinInetCache = false;

        if (_mediaPlayer != null)
        {
            try { _mediaPlayer.Pause(); } catch (Exception ex) { Safe.Ignore(ex, "CompositionVideoBackdropHost.Pause"); }
            try { _mediaPlayer.Source = null; } catch (Exception ex) { Safe.Ignore(ex, "CompositionVideoBackdropHost.ClearSource"); }
        }

        if (_currentMediaSource != null)
        {
            try { _currentMediaSource.Dispose(); } catch (Exception ex) { Safe.Ignore(ex, "CompositionVideoBackdropHost.DisposeSource"); }
            _currentMediaSource = null;
        }

        if (_currentStreamResource != null)
        {
            try { _currentStreamResource.Dispose(); } catch (Exception ex) { Safe.Ignore(ex, "CompositionVideoBackdropHost.DisposeStream"); }
            _currentStreamResource = null;
        }

        if (releasedUsesWinInet)
        {
            WinInetVideoCacheCleaner.ReleaseAndEvict(releasedPath);
        }
    }

    internal static string? TryBuildWinInetMmsUrl(string? url) =>
        WinInetVideoCacheCleaner.TryBuildWinInetMmsUrl(url);

    internal static void TryEvictWinInetCache(string? url) =>
        WinInetVideoCacheCleaner.EvictUrl(url);

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _loadGeneration++;
        _isActive = false;
        CurrentVideoPath = null;
        CancelOpenWatchdog();
        CancelSourceOpen();

        if (_ownerHwndSource != null)
        {
            _ownerHwndSource.RemoveHook(OnOwnerWndProc);
            _ownerHwndSource = null;
        }
        _ownerHookedHwnd = IntPtr.Zero;

        HideBackdropWindow();
        RestoreOwnerGlassStyles();

        _videoLooped = null;
        SyncLoopTrackingSubscription();
        if (_mediaPlayer != null)
        {
            _mediaPlayer.MediaOpened -= OnMediaPlayerOpened;
            _mediaPlayer.MediaEnded -= OnMediaPlayerEnded;
            _mediaPlayer.MediaFailed -= OnMediaPlayerFailed;
            _mediaPlayer.PlaybackSession.BufferingStarted -= OnBufferingStarted;
            _mediaPlayer.PlaybackSession.BufferingEnded -= OnBufferingEnded;
            _mediaPlayer.PlaybackSession.BufferingProgressChanged -= OnBufferingProgressChanged;
            _mediaPlayer.PlaybackSession.SeekCompleted -= OnSeekCompleted;
            ReleaseMediaSource();
        }
        VideoOpened = null;
        BufferingStateChanged = null;

        if (_surfaceBrush != null)
        {
            _surfaceBrush.Surface = null;
            _surfaceBrush.Dispose();
            _surfaceBrush = null;
        }

        _mediaSurface?.Dispose();
        _mediaSurface = null;

        _mediaPlayer?.Dispose();
        _mediaPlayer = null;

        _desktopTarget?.Dispose();
        _desktopTarget = null;

        _videoVisual?.Dispose();
        _videoVisual = null;

        _scrimVisual?.Dispose();
        _scrimVisual = null;
        _scrimBrush?.Dispose();
        _scrimBrush = null;

        _backgroundVisual?.Dispose();
        _backgroundVisual = null;
        _backgroundBrush?.Dispose();
        _backgroundBrush = null;

        _rootVisual?.Dispose();
        _rootVisual = null;

        _compositor?.Dispose();
        _compositor = null;

        if (_backdropHwndSource != null)
        {
            _backdropHwndSource.RemoveHook(OnBackdropWndProc);
            _backdropHwndSource.Dispose();
            _backdropHwndSource = null;
        }
    }

    private void ArmOpenWatchdog(int gen, string path)
    {
        CancelOpenWatchdog();
        var cts = new CancellationTokenSource();
        _openWatchdogCts = cts;
        CancellationToken token = cts.Token;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_isDisposed || token.IsCancellationRequested) return;
            _ownerWindow.Dispatcher.InvokeAsync(() =>
            {
                if (_isDisposed || !_isActive || gen != _loadGeneration || _videoVisual is null || _videoVisual.Opacity > 0f)
                {
                    return;
                }

                MediaPlaybackState state = _mediaPlayer?.PlaybackSession.PlaybackState ?? MediaPlaybackState.None;
                double bufPct = ReadBufferingProgress(_mediaPlayer?.PlaybackSession) * 100.0;
                VideoWallpaperLog.Warn("Playback", "Stall", $"c{gen} still waiting for MediaOpened after 6000ms (state={state}, buf={bufPct:0}%)  source={VideoWallpaperLog.SummarizeUrl(path)}");
            }).FireAndForget("CompositionVideoBackdropHost.OpenWatchdog");
        }, token).FireAndForget("CompositionVideoBackdropHost.OpenWatchdogTimer");
    }

    private void CancelOpenWatchdog()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _openWatchdogCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch { /* Best-effort cancel. */ }
        cts.Dispose();
    }
}
