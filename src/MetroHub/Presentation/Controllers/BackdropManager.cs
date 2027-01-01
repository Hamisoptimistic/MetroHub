using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Shaders;
using MetroHub.Presentation.Themes;

using MetroHub.Core.Media;

using MetroHub.Presentation.Media;

namespace MetroHub.Presentation.Controllers;

/// <summary>
/// Manages window backdrops (Mica, Acrylic, Windows Desktop Wallpaper, Custom Wallpapers, 
/// Bing Daily, Windows Spotlight Daily, video wallpapers, dimming, and parallax scrolling).
/// </summary>
public sealed class BackdropManager : IDisposable
{
    private static readonly SolidColorBrush FallbackDarkBrush = ThemeTokens.CreateFrozenBrush(Color.FromArgb(0xEE, 0x10, 0x10, 0x14));
    private static readonly ScaleTransform LoadingSupersampleTransform = CreateFrozenLoadingTransform();

    private static ScaleTransform CreateFrozenLoadingTransform()
    {
        var transform = new ScaleTransform(0.5, 0.5);
        transform.Freeze();
        return transform;
    }

    private static SolidColorBrush CreateAcrylicTintBrush(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.10, 0.95);
        byte alpha = (byte)Math.Round(255 * clamped);
        return ThemeTokens.CreateFrozenBrush(Color.FromArgb(alpha, 0x0D, 0x0D, 0x11));
    }

    private readonly Window _window;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Panel? _rootGrid;
    private readonly FrameworkElement? _customWallpaperHost;
    private readonly Image? _wallpaperImage;
    private readonly MediaElement? _wallpaperVideo;
    private readonly Border? _wallpaperScrim;
    private readonly TranslateTransform? _wallpaperTranslateTransform;
    private readonly TranslateTransform? _wallpaperVideoTranslateTransform;
    private readonly ScrollViewer? _contentScrollViewer;
    private readonly Action<string, bool> _toastAction;
    private readonly Action? _updateMenuChecksAction;
    private readonly FrameworkElement? _shaderHost;
    private readonly BackdropShaderDriver _shaderDriver;

    private int _wallpaperLoadGeneration;
    private string? _currentLoadedWallpaperPath;
    private CancellationTokenSource? _wallpaperCts;
    private TranslateTransform? _hostTranslateTransform;
    private BitmapSource? _blurredCacheSource;
    private ImageBrush? _blurredCacheBrush;
    private DispatcherTimer? _slideshowTimer;
    private CompositionVideoBackdropHost? _compositionVideoHost;
    private readonly OnlineMediaEngine _mediaEngine;
    private bool _isDisposed;
    private bool _isWpfVideoPausedByHost;
    private bool _isWpfVideoBuffering;
    private bool _isWpfVideoOpened;

    /// <summary>
    /// TEMPORARY: whether the static wallpaper layer is baked into a GPU texture right now.
    /// Read by the [ScrollPacing] probe so each burst states which structure it measured.
    /// </summary>
    public static bool WallpaperLayerCached { get; private set; }

    public string? CurrentLoadedWallpaperPath => _currentLoadedWallpaperPath;
    public BackdropShaderDriver ShaderDriver => _shaderDriver;
    public OnlineMediaEngine MediaEngine => _mediaEngine;

    public BackdropManager(
        Window window,
        Func<AppSettings> settingsProvider,
        Panel? rootGrid,
        FrameworkElement? customWallpaperHost,
        Image? wallpaperImage,
        MediaElement? wallpaperVideo,
        Border? wallpaperScrim,
        TranslateTransform? wallpaperTranslateTransform,
        TranslateTransform? wallpaperVideoTranslateTransform,
        ScrollViewer? contentScrollViewer,
        Action<string, bool> toastAction,
        Action? updateMenuChecksAction = null,
        FrameworkElement? shaderHost = null)
    {
        _window = window;
        _settingsProvider = settingsProvider;
        _rootGrid = rootGrid;
        _customWallpaperHost = customWallpaperHost;
        _wallpaperImage = wallpaperImage;
        _wallpaperVideo = wallpaperVideo;
        _wallpaperScrim = wallpaperScrim;
        _wallpaperTranslateTransform = wallpaperTranslateTransform;
        _wallpaperVideoTranslateTransform = wallpaperVideoTranslateTransform;
        _contentScrollViewer = contentScrollViewer;
        _toastAction = toastAction;
        _updateMenuChecksAction = updateMenuChecksAction;
        _shaderHost = shaderHost;
        _shaderDriver = new BackdropShaderDriver(_window, _customWallpaperHost);
        _mediaEngine = new OnlineMediaEngine(
            _window.Dispatcher,
            _settingsProvider,
            () => IsOnlineVideoBackdrop(_settingsProvider().BackdropType),
            GetMediaOutputSnapshot,
            SeekVideoOutput,
            PauseVideoOutput,
            ResumeVideoOutput,
            ApplyVideoOutputVolumeAndMute,
            SyncCompositionLoopTracking,
            TeardownWallpaperVideo,
            BeginNewWallpaperGeneration,
            () => _wallpaperLoadGeneration,
            UpdateWallpaperDisplayAsync,
            () => ApplyConfiguredBackdrop(force: true),
            resolved => ActivateVideoWallpaper(
                resolved.StreamUrl,
                _settingsProvider(),
                showToastOnError: false,
                string.IsNullOrWhiteSpace(resolved.AudioStreamUrl) ? null : resolved.AudioStreamUrl.Trim(),
                resolved.IsLive,
                preservePlaybackState: true,
                resolved.HttpHeaders,
                resolved.FileExtension,
                resolved.AudioHttpHeaders,
                resolved.AudioFileExtension,
                resolved.RequiresLiveSegmentProxy));

        _mediaEngine.ShuffleChanged += OnShuffleChanged;
        SettingsService.Instance.SettingChanged += OnSettingChanged;
        _window.IsVisibleChanged += OnWindowIsVisibleChanged;
        WinInetVideoCacheCleaner.ScheduleStartupSweep();
    }

    private void OnSettingChanged(string propertyName)
    {
        if (propertyName is not (
            nameof(AppSettings.BackdropType) or
            nameof(AppSettings.CustomWallpaperPath) or
            nameof(AppSettings.SlideshowFolderPath) or
            nameof(AppSettings.SlideshowIncludeSubfolders) or
            nameof(AppSettings.SlideshowIntervalMinutes) or
            nameof(AppSettings.SlideshowShuffle) or
            nameof(AppSettings.SlideshowCurrentPath) or
            nameof(AppSettings.OnlineVideoUrl) or
            nameof(AppSettings.OnlineVideoMaxHeight) or
            nameof(AppSettings.WallpaperEffect) or
            nameof(AppSettings.WallpaperDimOpacity) or
            nameof(AppSettings.WallpaperDimPreset) or
            nameof(AppSettings.AcrylicOpacity) or
            nameof(AppSettings.WallpaperParallax) or
            nameof(AppSettings.WallpaperOverlayEffect)))
        {
            return;
        }

        void Apply()
        {
            var settings = _settingsProvider();
            switch (propertyName)
            {
                case nameof(AppSettings.WallpaperParallax):
                    UpdateWallpaperParallax();
                    _updateMenuChecksAction?.Invoke();
                    break;
                case nameof(AppSettings.WallpaperDimOpacity) or nameof(AppSettings.WallpaperDimPreset):
                    ApplyScrim(settings.WallpaperDimOpacity);
                    _updateMenuChecksAction?.Invoke();
                    break;
                case nameof(AppSettings.AcrylicOpacity):
                    if (string.Equals(settings.BackdropType, "Acrylic", StringComparison.OrdinalIgnoreCase) && _rootGrid != null)
                        _rootGrid.Background = CreateAcrylicTintBrush(settings.AcrylicOpacity);
                    break;
                case nameof(AppSettings.SlideshowShuffle):
                    WallpaperSlideshowService.Instance.Invalidate();
                    break;
                case nameof(AppSettings.SlideshowCurrentPath):
                    AdvanceSlideshow();
                    break;
                case nameof(AppSettings.SlideshowIntervalMinutes) when IsSlideshowBackdrop(settings.BackdropType):
                    if (ShouldRefreshSlideshow(settings, DateTime.UtcNow)) ApplyConfiguredBackdrop();
                    else SyncSlideshowTimer(settings);
                    break;
                case nameof(AppSettings.SlideshowFolderPath) or nameof(AppSettings.SlideshowIncludeSubfolders):
                    WallpaperSlideshowService.Instance.Invalidate();
                    if (IsSlideshowBackdrop(settings.BackdropType)) ApplyConfiguredBackdrop();
                    break;
                case nameof(AppSettings.SlideshowIntervalMinutes):
                    break;
                case nameof(AppSettings.OnlineVideoUrl):
                    _mediaEngine.ResetRetryState();
                    _mediaEngine.ClearPendingRestore();
                    _mediaEngine.ClearQualityState();
                    if (IsOnlineVideoBackdrop(settings.BackdropType)) ApplyConfiguredBackdrop();
                    break;
                case nameof(AppSettings.OnlineVideoMaxHeight):
                    _mediaEngine.ResetRetryState();
                    int prefIdx = OnlineMediaEngine.FindHistoryItemIndex(settings.OnlineVideoHistory, settings.OnlineVideoUrl);
                    bool hasPerVideoOverride = prefIdx >= 0 && settings.OnlineVideoHistory[prefIdx].PreferredHeight > 0;
                    if (IsOnlineVideoBackdrop(settings.BackdropType) && !hasPerVideoOverride)
                    {
                        _mediaEngine.HotSwapQualityAsync(BeginNewWallpaperGeneration())
                            .FireAndForget("OnlineMediaEngine.HotSwapQuality");
                    }
                    break;
                case nameof(AppSettings.BackdropType):
                    _mediaEngine.ResetRetryState();
                    _mediaEngine.ClearPendingRestore();
                    _mediaEngine.ClearQualityState();
                    ApplyConfiguredBackdrop();
                    break;
                default:
                    ApplyConfiguredBackdrop();
                    break;
            }
        }

        if (_window.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(Apply).FireAndForget("BackdropManager.OnSettingChanged");
        }
        else
        {
            Apply();
        }
    }

    private bool _isBackdropConfigured;
    private DateTime _dailyRefreshDate;
    private bool _dailyWallpaperUpToDate;
    private DateTime _lastDailyAttemptLocal;

    public static bool IsSlideshowBackdrop(string? backdropType) =>
        string.Equals(backdropType, "Slideshow", StringComparison.OrdinalIgnoreCase);

    public static bool IsOnlineVideoBackdrop(string? backdropType) =>
        string.Equals(backdropType, "OnlineVideo", StringComparison.OrdinalIgnoreCase);

    public static bool IsDailyBackdrop(string? backdropType) =>
        string.Equals(backdropType, "BingDaily", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase);

    internal static TimeSpan GetSlideshowRemaining(AppSettings settings, DateTime utcNow)
    {
        if (!IsSlideshowBackdrop(settings.BackdropType) || string.IsNullOrWhiteSpace(settings.SlideshowFolderPath))
            return Timeout.InfiniteTimeSpan;
        if (string.IsNullOrWhiteSpace(settings.SlideshowCurrentPath) || !settings.SlideshowLastChangedUtc.HasValue || !File.Exists(settings.SlideshowCurrentPath))
            return TimeSpan.Zero;

        TimeSpan remaining = TimeSpan.FromMinutes(Math.Max(1, settings.SlideshowIntervalMinutes)) - (utcNow - settings.SlideshowLastChangedUtc.Value);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal static bool ShouldRefreshSlideshow(AppSettings settings, DateTime utcNow) =>
        GetSlideshowRemaining(settings, utcNow) == TimeSpan.Zero;

    internal static bool ShouldRefreshDailyBackdrop(
        string? backdropType,
        bool isBackdropConfigured,
        DateTime loadedEffectiveDate,
        bool upToDate,
        DateTime lastAttemptLocal,
        DateTime nowLocal)
    {
        if (!isBackdropConfigured) return true;
        if (!IsDailyBackdrop(backdropType)) return false;
        if (DailyWallpaperService.GetEffectiveDailyDate(nowLocal) != loadedEffectiveDate.Date) return true;
        return !upToDate && (nowLocal - lastAttemptLocal) >= TimeSpan.FromMinutes(15);
    }

    public void InvalidateBackdrop()
    {
        _isBackdropConfigured = false;
        _dailyWallpaperUpToDate = false;
        _mediaEngine.ResetRetryState();
    }

    public void RefreshSystemBackdropIfNeeded()
    {
        var settings = _settingsProvider();
        if (IsWallpaperBackdrop(settings.BackdropType)) return;

        IntPtr hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;

        ApplySystemBackdrop(hwnd, settings);
    }

    private void ApplySystemBackdrop(IntPtr hwnd, AppSettings settings)
    {
        if (string.Equals(settings.BackdropType, "Acrylic", StringComparison.OrdinalIgnoreCase))
        {
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_TRANSIENTWINDOW);
            if (_rootGrid != null)
            {
                _rootGrid.Background = CreateAcrylicTintBrush(settings.AcrylicOpacity);
            }
        }
        else if (string.Equals(settings.BackdropType, "MicaAlt", StringComparison.OrdinalIgnoreCase))
        {
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_TABBEDWINDOW);
            if (_rootGrid != null)
            {
                _rootGrid.Background = System.Windows.Media.Brushes.Transparent;
            }
        }
        else
        {
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_MAINWINDOW);
            if (_rootGrid != null)
            {
                _rootGrid.Background = System.Windows.Media.Brushes.Transparent;
            }
        }
    }

    internal void PrepareDeferredOnlineVideoBackdrop()
    {
        IntPtr hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;

        PrepareTransparentWindowSurface(hwnd);
        NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_NONE);
        if (_rootGrid != null)
        {
            _rootGrid.Background = FallbackDarkBrush;
        }
        _updateMenuChecksAction?.Invoke();
        _isBackdropConfigured = true;

        var settings = _settingsProvider();
        if (string.IsNullOrWhiteSpace(settings.OnlineVideoUrl)) return;

        int historyIdx = OnlineMediaEngine.FindHistoryItemIndex(settings.OnlineVideoHistory, settings.OnlineVideoUrl);
        OnlineVideoHistoryItem? history = historyIdx >= 0 ? settings.OnlineVideoHistory[historyIdx] : null;
        _mediaEngine.EnterDeferredStartup(history?.IsAudioOnly == true, history?.IsLive == true);
    }

    private void PrepareTransparentWindowSurface(IntPtr hwnd)
    {
        _window.Background = System.Windows.Media.Brushes.Transparent;
        var hs = HwndSource.FromHwnd(hwnd);
        if (hs?.CompositionTarget != null)
        {
            hs.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
        }
    }

    public void ApplyConfiguredBackdrop(bool force = true)
    {
        var settings = _settingsProvider();
        DateTime nowLocal = DateTime.Now;

        if (!force && _isBackdropConfigured)
        {
            if (IsSlideshowBackdrop(settings.BackdropType))
            {
                if (ShouldRefreshSlideshow(settings, DateTime.UtcNow))
                {
                    UpdateWallpaperDisplayAsync(forceAdvanceSlideshow: true, BeginNewWallpaperGeneration())
                        .FireAndForget("BackdropManager.RefreshSlideshow");
                }
                else
                {
                    SyncSlideshowTimer(settings);
                }
                return;
            }

            if (!ShouldRefreshDailyBackdrop(
                settings.BackdropType,
                _isBackdropConfigured,
                _dailyRefreshDate,
                _dailyWallpaperUpToDate,
                _lastDailyAttemptLocal,
                nowLocal))
            {
                return;
            }

            _dailyRefreshDate = DailyWallpaperService.GetEffectiveDailyDate(nowLocal);
            _lastDailyAttemptLocal = nowLocal;
            UpdateWallpaperDisplayAsync(BeginNewWallpaperGeneration()).FireAndForget("BackdropManager.RefreshDailyWallpaper");
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;

        PrepareTransparentWindowSurface(hwnd);

        bool isLiveShader = IsLiveShader(settings.BackdropType);
        bool isStaticWallpaper = IsStaticWallpaper(settings.BackdropType);

        if (isLiveShader)
        {
            _slideshowTimer?.Stop();
            var ct = BeginNewWallpaperGeneration();
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_NONE);
            if (_rootGrid != null)
            {
                _rootGrid.Background = System.Windows.Media.Brushes.Transparent;
            }
            UpdateLiveShaderDisplayAsync(ct).FireAndForget("BackdropManager.UpdateLiveShaderDisplay");
        }
        else if (isStaticWallpaper)
        {
            var ct = BeginNewWallpaperGeneration();
            NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_NONE);
            if (_rootGrid != null)
            {
                _rootGrid.Background = System.Windows.Media.Brushes.Transparent;
            }
            UpdateWallpaperDisplayAsync(ct).FireAndForget("BackdropManager.UpdateWallpaperDisplay");
        }
        else
        {
            _slideshowTimer?.Stop();
            DetachShader();
            CancelPendingWallpaperLoad();
            TeardownWallpaperVideo();
            ClearStaticWallpaperImage();
            ResetCustomWallpaperHost();

            if (_shaderHost != null)
            {
                _shaderHost.Effect = null;
                _shaderHost.Visibility = Visibility.Collapsed;
            }

            if (_customWallpaperHost != null)
            {
                _customWallpaperHost.Visibility = Visibility.Collapsed;
            }

            _currentLoadedWallpaperPath = null;

            ApplySystemBackdrop(hwnd, settings);
        }

        _updateMenuChecksAction?.Invoke();
        _isBackdropConfigured = true;

        // TEMPORARY scroll-diagnostic marker. Remove together with the [ScrollPacing] probe.
        try
        {
            string imageInfo = _wallpaperImage?.Source is BitmapSource bmp
                ? $"{bmp.PixelWidth}x{bmp.PixelHeight}"
                : "none";
            var cache = (_customWallpaperHost?.CacheMode as BitmapCache)
                ?? (_wallpaperImage?.CacheMode as BitmapCache);
            int cacheScale = cache != null
                ? (int)Math.Round(cache.RenderAtScale * 100)
                : 0;
            string scaling = _wallpaperImage is null
                ? "n/a"
                : RenderOptions.GetBitmapScalingMode(_wallpaperImage).ToString();

            string message = FormattableString.Invariant($"[BackdropMode] type={settings.BackdropType} parallax={settings.WallpaperParallax} image={imageInfo} cacheScalePct={cacheScale} scaling={scaling} window={_window.ActualWidth:F0}x{_window.ActualHeight:F0}");

            ScrollTrace.Write(message);
            Serilog.Log.Information("{BackdropLine}", message);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "BackdropManager.DiagnosticMarker");
        }
    }

    public void UpdateWallpaperParallax()
    {
        if (_customWallpaperHost == null && _wallpaperTranslateTransform == null && _wallpaperVideoTranslateTransform == null)
            return;

        var settings = _settingsProvider();
        bool isCompositionVideo = _compositionVideoHost?.IsActive == true;
        bool isVideoActive = isCompositionVideo || _wallpaperVideo is { Visibility: Visibility.Visible };

        if (!SupportsParallax(settings.BackdropType) || !settings.WallpaperParallax || _contentScrollViewer == null)
        {
            _compositionVideoHost?.SetParallax(false, 0.0);
            ResetHostParallax();
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
            return;
        }

        double ratio = GetParallaxRatio();
        double shift = -ratio * 90.0;

        if (isCompositionVideo)
        {
            _compositionVideoHost!.SetParallax(true, ratio);
            ResetHostParallax();
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
            return;
        }

        if (isVideoActive)
        {
            if (_customWallpaperHost?.CacheMode != null) ClearWallpaperLayerCache();
            ResetHostParallax();
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = shift;
            return;
        }

        // Static image wallpaper: move the cached host quad on GPU without invalidating its BitmapCache
        if (_customWallpaperHost != null)
        {
            _customWallpaperHost.Margin = new Thickness(0, 0, 0, -90);
            var hostTransform = GetOrCreateHostTranslateTransform();
            if (hostTransform != null) hostTransform.Y = shift;
        }
        if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
        if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
    }

    public void SetWallpaperDim(double opacity)
    {
        var settings = _settingsProvider();
        settings.WallpaperDimOpacity = opacity;
        SettingsService.Instance.NotifyChanged(nameof(AppSettings.WallpaperDimOpacity));
    }

    public void TeardownWallpaperVideo()
    {
        _compositionVideoHost?.StopAndHide();
        StopWpfWallpaperVideoElement();
        _mediaEngine.ResetPlaybackState();
        SyncContentScrollViewerCache();
    }

    public void PauseVideo(bool hideBackdropWindow = true) => _mediaEngine.Pause(hideBackdropWindow);

    public void ResumeVideo() => _mediaEngine.Resume();

    private void PauseVideoOutput(bool hideBackdropWindow)
    {
        if (_compositionVideoHost is { IsActive: true } compHost)
        {
            compHost.Pause(hideBackdropWindow);
            return;
        }

        if (_wallpaperVideo != null)
        {
            _isWpfVideoPausedByHost = true;
            try { _wallpaperVideo.Pause(); } catch (Exception ex) { Safe.Log(ex, "BackdropManager.PauseVideo"); }
        }
    }

    private void ResumeVideoOutput()
    {
        if (_compositionVideoHost is { IsActive: true } compHost)
        {
            compHost.Resume();
            return;
        }

        if (_wallpaperVideo is { Visibility: Visibility.Visible, Source: not null })
        {
            _isWpfVideoPausedByHost = false;
            if (!_mediaEngine.IsHoldingVideoForAudio)
            {
                try { _wallpaperVideo.Play(); } catch (Exception ex) { Safe.Log(ex, "BackdropManager.ResumeVideo"); }
            }
        }
    }

    private MediaOutputSnapshot GetMediaOutputSnapshot()
    {
        if (_compositionVideoHost is { IsActive: true } compHost)
        {
            TimeSpan natural = compHost.NaturalDuration;
            bool validDuration = natural > TimeSpan.Zero && natural < TimeSpan.FromDays(1);
            return new MediaOutputSnapshot(
                true,
                compHost.IsOpeningOrBuffering,
                compHost.BufferingProgress,
                compHost.Position,
                validDuration ? natural : TimeSpan.Zero,
                compHost.CanSeek && validDuration,
                compHost.LastNaturalWidth,
                compHost.LastNaturalHeight);
        }

        if (_wallpaperVideo is { Visibility: Visibility.Visible, Source: not null })
        {
            TimeSpan duration = _wallpaperVideo.NaturalDuration.HasTimeSpan
                ? _wallpaperVideo.NaturalDuration.TimeSpan
                : TimeSpan.Zero;
            double progress = Safe.Try(
                () => _wallpaperVideo.BufferingProgress,
                fallback: _isWpfVideoOpened && !_isWpfVideoBuffering ? 1.0 : 0.0,
                "BackdropManager.WpfBufferingProgress");
            return new MediaOutputSnapshot(
                true,
                !_isWpfVideoOpened || _isWpfVideoBuffering,
                progress,
                _wallpaperVideo.Position,
                duration,
                duration > TimeSpan.Zero,
                (uint)Math.Max(0, _wallpaperVideo.NaturalVideoWidth),
                (uint)Math.Max(0, _wallpaperVideo.NaturalVideoHeight));
        }

        return new MediaOutputSnapshot(false, false, 0.0, TimeSpan.Zero, TimeSpan.Zero, false, 0, 0);
    }

    private TimeSpan? SeekVideoOutput(TimeSpan position)
    {
        if (_compositionVideoHost is { IsActive: true } compHost)
        {
            return compHost.Seek(position);
        }

        if (_wallpaperVideo is { Visibility: Visibility.Visible, Source: not null } &&
            _wallpaperVideo.NaturalDuration.HasTimeSpan)
        {
            TimeSpan duration = _wallpaperVideo.NaturalDuration.TimeSpan;
            TimeSpan clamped = position < TimeSpan.Zero ? TimeSpan.Zero : (position > duration ? duration : position);
            _wallpaperVideo.Position = clamped;
            return clamped;
        }

        return null;
    }

    private void ApplyVideoOutputVolumeAndMute(double volume, bool isMuted)
    {
        if (_compositionVideoHost is { IsActive: true } compHost)
        {
            compHost.SetVolume(volume);
            compHost.SetMuted(isMuted);
        }
        if (_wallpaperVideo is { Visibility: Visibility.Visible })
        {
            _wallpaperVideo.IsMuted = isMuted;
            _wallpaperVideo.Volume = isMuted ? 0.0 : volume;
        }
    }

    internal void NotifyWpfVideoOpened()
    {
        _isWpfVideoOpened = true;
        _isWpfVideoBuffering = false;
        _mediaEngine.ApplyPendingRestore();
        if (_isWpfVideoPausedByHost || _mediaEngine.IsPausedByUser || _mediaEngine.IsHoldingVideoForAudio)
        {
            Safe.TryIgnore(() => _wallpaperVideo?.Pause(), "BackdropManager.NotifyWpfVideoOpened");
        }
        _mediaEngine.NotifyVideoOpened();
        uint w = (uint)Math.Max(0, _wallpaperVideo?.NaturalVideoWidth ?? 0);
        uint h = (uint)Math.Max(0, _wallpaperVideo?.NaturalVideoHeight ?? 0);
        string dur = _wallpaperVideo?.NaturalDuration is { HasTimeSpan: true } nd
            ? nd.TimeSpan.ToString(nd.TimeSpan.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture)
            : "live";
        bool canSeek = _wallpaperVideo?.NaturalDuration.HasTimeSpan ?? false;
        _mediaEngine.EmitPendingPlaybackCard("WpfMediaElement", w, h, dur, canSeek, 0);
        _mediaEngine.NotifyStateChanged();
    }

    internal void NotifyWpfVideoBuffering(bool isBuffering)
    {
        _isWpfVideoBuffering = isBuffering;
        _mediaEngine.NotifyVideoBuffering(isBuffering);
    }

    internal void NotifyWpfVideoLooped() => _mediaEngine.NotifyVideoLooped(TimeSpan.Zero);

    private void StopWpfWallpaperVideoElement()
    {
        _isWpfVideoPausedByHost = false;
        _isWpfVideoBuffering = false;
        _isWpfVideoOpened = false;
        if (_wallpaperVideo == null) return;
        string? previousUrl = _wallpaperVideo.Source?.OriginalString;
        try { _wallpaperVideo.BeginAnimation(UIElement.OpacityProperty, null); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Opacity"); }
        try { _wallpaperVideo.Effect = null; } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Effect"); }
        try { _wallpaperVideo.Stop(); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Stop"); }
        try { _wallpaperVideo.Source = null; } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Source"); }
        try { _wallpaperVideo.Close(); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Close"); }
        WinInetVideoCacheCleaner.ReleaseAndEvict(previousUrl);
        _wallpaperVideo.Visibility = Visibility.Collapsed;
        SyncContentScrollViewerCache();
    }

    private double GetParallaxRatio()
    {
        if (_contentScrollViewer == null || _contentScrollViewer.ScrollableHeight <= 0)
        {
            return 0.0;
        }

        return Math.Clamp(_contentScrollViewer.VerticalOffset / _contentScrollViewer.ScrollableHeight, 0.0, 1.0);
    }

    public CancellationToken BeginNewWallpaperGeneration()
    {
        _mediaEngine.ClearLiveResyncing();
        _wallpaperLoadGeneration++;
        if (_wallpaperCts != null)
        {
            try
            {
                _wallpaperCts.Cancel();
                _wallpaperCts.Dispose();
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "BackdropManager.WallpaperCts");
            }
            _wallpaperCts = null;
        }

        _wallpaperCts = new CancellationTokenSource();
        return _wallpaperCts.Token;
    }

    public void CancelPendingWallpaperLoad()
    {
        DetachShader();
        _mediaEngine.ClearLiveResyncing();
        _wallpaperLoadGeneration++;
        if (_wallpaperCts != null)
        {
            try
            {
                _wallpaperCts.Cancel();
                _wallpaperCts.Dispose();
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "BackdropManager.WallpaperCts");
            }
            _wallpaperCts = null;
        }
    }

    public Task UpdateLiveShaderDisplayAsync(CancellationToken ct)
    {
        if (_customWallpaperHost == null || _shaderHost == null || _wallpaperScrim == null)
            return Task.CompletedTask;

        int currentGen = _wallpaperLoadGeneration;
        if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration)
            return Task.CompletedTask;

        var settings = _settingsProvider();
        string shaderName = settings.WallpaperEffect ?? "Starfield";

        ApplyScrim(settings.WallpaperDimOpacity);

        // Teardown static image completely to free RAM
        ClearStaticWallpaperImage();
        _currentLoadedWallpaperPath = null;

        TeardownWallpaperVideo();
        ResetCustomWallpaperHost();

        _customWallpaperHost.Visibility = Visibility.Visible;
        _shaderHost.Visibility = Visibility.Visible;
        UpdateWallpaperParallax();

        if (MetroShaderEffect.TryCreate(shaderName) is { } shader &&
            (BackdropShaderDriver.IsHardwareAccelerated || _shaderDriver.BypassHardwareTierCheck))
        {
            if (_shaderHost.Effect is MetroShaderEffect active &&
                string.Equals(active.ShaderName, shader.ShaderName, StringComparison.OrdinalIgnoreCase) &&
                ReferenceEquals(active.Input, shader.Input))
            {
                active.EffectParams = shader.EffectParams;
                active.AtmosphereColor = shader.AtmosphereColor;
                AttachShader(active);
                return Task.CompletedTask;
            }

            _shaderHost.Effect = shader;
            AttachShader(shader);
        }
        else
        {
            DetachShader();
            _shaderHost.Effect = null;
        }

        return Task.CompletedTask;
    }

    public void AdvanceSlideshow()
    {
        var settings = _settingsProvider();
        if (!IsSlideshowBackdrop(settings.BackdropType)) return;
        UpdateWallpaperDisplayAsync(forceAdvanceSlideshow: true, BeginNewWallpaperGeneration())
            .FireAndForget("BackdropManager.AdvanceSlideshow");
    }

    public Task UpdateWallpaperDisplayAsync(CancellationToken ct) =>
        UpdateWallpaperDisplayAsync(forceAdvanceSlideshow: false, ct);

    private async Task UpdateWallpaperDisplayAsync(bool forceAdvanceSlideshow, CancellationToken ct)
    {
        if (_customWallpaperHost == null || _wallpaperImage == null || _wallpaperScrim == null) return;

        DetachShader();

        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }

        int currentGen = _wallpaperLoadGeneration;
        var settings = _settingsProvider();
        string backdropType = settings.BackdropType;
        if (!IsSlideshowBackdrop(backdropType)) _slideshowTimer?.Stop();

        // Apply scrim dim opacity immediately with frozen Freezable brush
        ApplyScrim(settings.WallpaperDimOpacity);

        string? lastError = null;

        try
        {
            if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

            string? imagePath = null;
            string? videoSource = null;
            string? audioSource = null;
            IReadOnlyDictionary<string, string>? videoHeaders = null;
            string? videoFileExtension = null;
            IReadOnlyDictionary<string, string>? audioHeaders = null;
            string? audioFileExtension = null;
            bool videoIsLive = false;
            bool videoRequiresLiveProxy = false;

            if (string.Equals(backdropType, "DesktopWallpaper", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = GetActiveDesktopWallpaperPath();
            }
            else if (string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = settings.CustomWallpaperPath;
            }
            else if (string.Equals(backdropType, "Slideshow", StringComparison.OrdinalIgnoreCase))
            {
                DateTime utcNow = DateTime.UtcNow;
                var request = new SlideshowRequest(
                    settings.SlideshowFolderPath,
                    settings.SlideshowIncludeSubfolders,
                    settings.SlideshowIntervalMinutes,
                    settings.SlideshowShuffle,
                    settings.SlideshowCurrentPath,
                    settings.SlideshowLastChangedUtc);

                var resolution = await WallpaperSlideshowService.Instance
                    .ResolveSlideAsync(request, utcNow, forceAdvanceSlideshow, ct)
                    .ConfigureAwait(true);

                if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

                imagePath = resolution.FilePath;
                if (resolution.StateChanged)
                {
                    settings.SlideshowCurrentPath = imagePath;
                    settings.SlideshowLastChangedUtc = imagePath != null ? utcNow : null;
                    SettingsService.Instance.Save();
                }

                SyncSlideshowTimer(settings);
            }
            else if (string.Equals(backdropType, "BingDaily", StringComparison.OrdinalIgnoreCase))
            {
                bool isConfirmedToday;
                (imagePath, isConfirmedToday) = await DailyWallpaperService.Instance.GetBingDailyWallpaperAsync(ct).ConfigureAwait(true);
                RecordDailyAttempt(imagePath, isConfirmedToday);
            }
            else if (string.Equals(backdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase))
            {
                bool isConfirmedToday;
                (imagePath, isConfirmedToday) = await DailyWallpaperService.Instance.GetSpotlightDailyWallpaperAsync(ct).ConfigureAwait(true);
                RecordDailyAttempt(imagePath, isConfirmedToday);
            }
            else if (IsOnlineVideoBackdrop(backdropType))
            {
                _dailyWallpaperUpToDate = false;
                if (!string.IsNullOrWhiteSpace(settings.OnlineVideoUrl))
                {
                    StartOnlineVideoLoadingShader();
                    int requestedHeight = _mediaEngine.Force1080Fallback ? 1080 : OnlineMediaEngine.GetEffectiveOnlineVideoHeight(settings, settings.OnlineVideoUrl);
                    var resolveSw = System.Diagnostics.Stopwatch.StartNew();
                    OnlineVideoResolution resolved = await OnlineVideoResolver.Instance
                        .ResolveAsync(settings.OnlineVideoUrl, requestedHeight, null, ct)
                        .ConfigureAwait(true);
                    long resolveElapsedMs = resolveSw.ElapsedMilliseconds;

                    if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration)
                    {
                        VideoWallpaperLog.Info("Backdrop", "Discard", $"g{currentGen} discarded (cancelled={ct.IsCancellationRequested}  activeGen={_wallpaperLoadGeneration})");
                        return;
                    }

                    resolved = OnlineMediaEngine.SyncOnlineVideoHistoryEntry(settings, settings.OnlineVideoUrl, resolved);
                    OnlineVideoResolver.Instance.TryScheduleSelfUpdateIfDue(settings, SaveSettingsFromBackground);
                    _mediaEngine.SetResolvedState(resolved, settings.OnlineVideoUrl, resolveElapsedMs);
                    videoSource = resolved.StreamUrl;
                    videoIsLive = resolved.IsLive;
                    videoRequiresLiveProxy = resolved.RequiresLiveSegmentProxy;
                    audioSource = resolved.AudioStreamUrl;
                    videoHeaders = resolved.HttpHeaders;
                    videoFileExtension = resolved.FileExtension;
                    audioHeaders = resolved.AudioHttpHeaders;
                    audioFileExtension = resolved.AudioFileExtension;
                    if (resolved.IsAudioOnly)
                    {
                        LoadAudioCoverWallpaperAsync(resolved.ThumbnailUrl, settings.WallpaperDimOpacity, currentGen, ct, resolved.Title, resolved.Channel)
                            .FireAndForget("BackdropManager.LoadAudioCoverWallpaper");
                    }
                }
                else
                {
                    _mediaEngine.ClearQualityState();
                    VideoWallpaperLog.Warn("Backdrop", "Empty", $"g{currentGen} OnlineVideo active but OnlineVideoUrl is empty");
                }
            }
            else
            {
                _dailyWallpaperUpToDate = false;
            }

            // If user switched backdrop while awaiting, discard this stale result
            if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

            if (!string.IsNullOrEmpty(videoSource))
            {
                bool hasPendingRestore = _mediaEngine.HasMatchingPendingRestore(settings.OnlineVideoUrl);
                if (ActivateVideoWallpaper(
                    videoSource,
                    settings,
                    showToastOnError: false,
                    audioSource,
                    videoIsLive,
                    preservePlaybackState: hasPendingRestore,
                    videoHeaders,
                    videoFileExtension,
                    audioHeaders,
                    audioFileExtension,
                    videoRequiresLiveProxy))
                {
                    return;
                }
            }
            else if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
            {
                if (!IsSlideshowBackdrop(backdropType) && DailyWallpaperService.IsVideoWallpaper(imagePath))
                {
                    if (ActivateVideoWallpaper(imagePath, settings, showToastOnError: true))
                    {
                        return;
                    }
                }

                // Static image wallpaper path: release any video decoder resources
                TeardownWallpaperVideo();

                ApplyScrim(settings.WallpaperDimOpacity);

                // If the exact same wallpaper is already active, reuse without reloading
                if (string.Equals(_currentLoadedWallpaperPath, imagePath, StringComparison.OrdinalIgnoreCase) &&
                    _wallpaperImage.Source != null)
                {
                    _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
                    _wallpaperImage.Opacity = 1.0;
                    _wallpaperImage.Visibility = Visibility.Visible;
                    _customWallpaperHost.Visibility = Visibility.Visible;
                    UpdateWallpaperParallax();
                    ApplyWallpaperOverlayEffect(_wallpaperImage, settings);
                    return;
                }

                DetachShader();
                _wallpaperImage.Effect = null;

                // Decode at exact 1:1 screen pixel width (up to 3840 max on 4K, downscale only)
                double screenW = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
                var (bmp, error) = await DailyWallpaperService.TryLoadWallpaperAsync(imagePath, screenW, ct).ConfigureAwait(true);
                lastError = error;

                if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

                if (bmp != null)
                {
                    _currentLoadedWallpaperPath = imagePath;
                    _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
                    _wallpaperImage.Opacity = 1.0;
                    _wallpaperImage.Source = bmp;
                    _wallpaperImage.Visibility = Visibility.Visible;
                    _customWallpaperHost.Visibility = Visibility.Visible;
                    UpdateWallpaperParallax();
                    ApplyWallpaperOverlayEffect(_wallpaperImage, settings);

                    // Fade in the cached host layer so GPU texture isn't re-baked during animation
                    var anim = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200));
                    anim.Completed += (_, _) =>
                    {
                        _customWallpaperHost.BeginAnimation(UIElement.OpacityProperty, null);
                        _customWallpaperHost.Opacity = 1.0;
                    };
                    _customWallpaperHost.BeginAnimation(UIElement.OpacityProperty, anim);
                    return;
                }
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            Safe.Ignore(ex, "BackdropManager.UpdateWallpaperDisplayAsync");
            if (IsOnlineVideoBackdrop(backdropType))
            {
                VideoWallpaperLog.Info("Backdrop", "Cancel", $"g{currentGen} OnlineVideo load cancelled");
            }
            return;
        }
        catch (Exception ex)
        {
            if (IsOnlineVideoBackdrop(backdropType))
            {
                VideoWallpaperLog.Error(ex, "BackdropManager.UpdateWallpaperDisplayAsync", "Backdrop", "Failed", $"g{currentGen}  backdrop={backdropType}");
                OnlineVideoResolver.Instance.TryScheduleSelfUpdateIfDue(settings, SaveSettingsFromBackground);
                if (!string.IsNullOrWhiteSpace(settings.OnlineVideoUrl) && _mediaEngine.TrySkipDeadShuffleLink())
                {
                    return;
                }
            }
            else if (DailyWallpaperService.IsVideoWallpaper(settings.CustomWallpaperPath))
            {
                VideoWallpaperLog.Error(ex, "BackdropManager.UpdateWallpaperDisplayAsync", "Backdrop", "Failed", $"g{currentGen}  backdrop={backdropType}");
            }
            else
            {
                Safe.Log(ex, "BackdropManager.UpdateWallpaperDisplayAsync");
            }
            lastError ??= ex.Message;
        }

        if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

        // Fallback to dark background if no image or video could be loaded
        if (IsOnlineVideoBackdrop(backdropType))
        {
            VideoWallpaperLog.Warn("Backdrop", "Fallback", $"g{currentGen} falling back to dark background  lastError={lastError ?? "none"}");
        }
        if (IsSlideshowBackdrop(backdropType) && !string.IsNullOrEmpty(settings.SlideshowCurrentPath))
        {
            settings.SlideshowCurrentPath = null;
            settings.SlideshowLastChangedUtc = null;
            SettingsService.Instance.Save();
        }
        _currentLoadedWallpaperPath = null;
        DetachShader();
        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }
        ClearStaticWallpaperImage();
        TeardownWallpaperVideo();
        ResetCustomWallpaperHost();
        if (_customWallpaperHost != null)
        {
            _customWallpaperHost.Visibility = Visibility.Collapsed;
        }
        if (_rootGrid != null)
        {
            _rootGrid.Background = FallbackDarkBrush;
        }

        if (!string.IsNullOrEmpty(lastError) &&
            (string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase) || IsOnlineVideoBackdrop(backdropType)))
        {
            string displayError = IsOnlineVideoBackdrop(backdropType)
                ? OnlineVideoResolver.FormatResolveError(lastError)
                : lastError;
            _toastAction(displayError, true);
        }
    }

    private void SaveSettingsFromBackground()
    {
        if (_window.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(() => Safe.Try(SettingsService.Instance.Save, "BackdropManager.SelfUpdateSave"))
                .FireAndForget("BackdropManager.SelfUpdateSave");
        }
        else
        {
            Safe.Try(SettingsService.Instance.Save, "BackdropManager.SelfUpdateSave");
        }
    }

    private void RecordDailyAttempt(string? imagePath, bool isConfirmedToday)
    {
        DateTime nowLocal = DateTime.Now;
        _dailyRefreshDate = DailyWallpaperService.GetEffectiveDailyDate(nowLocal);
        _lastDailyAttemptLocal = nowLocal;
        _dailyWallpaperUpToDate =
            isConfirmedToday &&
            !string.IsNullOrEmpty(imagePath) &&
            File.Exists(imagePath);
    }

    public static bool IsStaticWallpaper(string? backdropType) =>
        string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "Slideshow", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "DesktopWallpaper", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "BingDaily", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase) ||
        IsOnlineVideoBackdrop(backdropType);

    public static bool IsLiveShader(string? backdropType) =>
        string.Equals(backdropType, "LiveShader", StringComparison.OrdinalIgnoreCase);

    public static bool IsWallpaperBackdrop(string? backdropType) =>
        IsStaticWallpaper(backdropType) || IsLiveShader(backdropType);

    public static bool SupportsDimming(string? backdropType) =>
        IsWallpaperBackdrop(backdropType);

    public static bool SupportsParallax(string? backdropType) =>
        IsStaticWallpaper(backdropType);

    public static bool SupportsOverlayEffects(string? backdropType) =>
        IsStaticWallpaper(backdropType);

    private void ApplyWallpaperOverlayEffect(FrameworkElement targetElement, AppSettings settings)
    {
        if (!ReferenceEquals(targetElement, _wallpaperImage) && _wallpaperImage != null)
        {
            _wallpaperImage.Effect = null;
        }
        if (!ReferenceEquals(targetElement, _wallpaperVideo) && _wallpaperVideo != null)
        {
            _wallpaperVideo.Effect = null;
        }

        if (MetroShaderEffect.TryCreateOverlayEffect(settings.WallpaperOverlayEffect) is { } effect &&
            (BackdropShaderDriver.IsHardwareAccelerated || _shaderDriver.BypassHardwareTierCheck))
        {
            // Animated effects must bypass BitmapCache so WPF does not re-bake an offscreen texture every frame.
            ClearWallpaperLayerCache();

            ImageBrush? blurredBrush = targetElement is Image img && img.Source is BitmapSource src
                ? GetOrCreateBlurredBackdropBrush(src)
                : null;
            var targetParams = new System.Windows.Media.Media3D.Point4D(
                effect.EffectParams.X,
                effect.EffectParams.Y,
                effect.EffectParams.Z,
                blurredBrush != null ? 1.0 : 0.0);

            if (targetElement.Effect is MetroShaderEffect active &&
                string.Equals(active.ShaderName, effect.ShaderName, StringComparison.OrdinalIgnoreCase))
            {
                active.EffectParams = targetParams;
                if (!ReferenceEquals(active.NightInput, blurredBrush))
                {
                    active.NightInput = blurredBrush;
                }
                AttachShader(active);
                return;
            }

            effect.EffectParams = targetParams;
            effect.NightInput = blurredBrush;
            targetElement.Effect = effect;
            AttachShader(effect);
            return;
        }

        DetachShader();
        targetElement.Effect = null;
        if (ReferenceEquals(targetElement, _wallpaperImage))
        {
            AttachWallpaperLayerCache();
        }
    }

    private ImageBrush? GetOrCreateBlurredBackdropBrush(BitmapSource source)
    {
        if (ReferenceEquals(_blurredCacheSource, source) && _blurredCacheBrush != null)
        {
            return _blurredCacheBrush;
        }

        try
        {
            const int targetMaxWidth = 240;
            BitmapSource scaled = source;
            if (source.PixelWidth > targetMaxWidth)
            {
                double scale = (double)targetMaxWidth / source.PixelWidth;
                var tb = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                tb.Freeze();
                scaled = tb;
            }

            if (scaled.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                scaled = converted;
            }

            int w = Math.Max(1, scaled.PixelWidth);
            int h = Math.Max(1, scaled.PixelHeight);
            int stride = w * 4;
            byte[] bufA = new byte[h * stride];
            byte[] bufB = new byte[h * stride];
            scaled.CopyPixels(bufA, stride, 0);

            // Three separable box-blur passes at 240px width approximate a wide, creamy Gaussian bokeh (~2-4ms once).
            const int radius = 5;
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurHorizontal(bufA, bufB, w, h, radius);
                BoxBlurVertical(bufB, bufA, w, h, radius);
            }

            var blurredBmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bufA, stride);
            blurredBmp.Freeze();

            var brush = new ImageBrush(blurredBmp)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
            brush.Freeze();

            _blurredCacheSource = source;
            _blurredCacheBrush = brush;
            return brush;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "BackdropManager.CreateBlurredBackdropBrush");
            return null;
        }
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int kernel = (radius * 2) + 1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int b = 0, g = 0, r = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(x + k, 0, width - 1);
                    int idx = row + sx * 4;
                    b += src[idx];
                    g += src[idx + 1];
                    r += src[idx + 2];
                }
                int outIdx = row + x * 4;
                dst[outIdx] = (byte)(b / kernel);
                dst[outIdx + 1] = (byte)(g / kernel);
                dst[outIdx + 2] = (byte)(r / kernel);
                dst[outIdx + 3] = 255;
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int kernel = (radius * 2) + 1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int b = 0, g = 0, r = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(y + k, 0, height - 1);
                    int idx = (sy * width + x) * 4;
                    b += src[idx];
                    g += src[idx + 1];
                    r += src[idx + 2];
                }
                int outIdx = (y * width + x) * 4;
                dst[outIdx] = (byte)(b / kernel);
                dst[outIdx + 1] = (byte)(g / kernel);
                dst[outIdx + 2] = (byte)(r / kernel);
                dst[outIdx + 3] = 255;
            }
        }
    }

    private void ApplyScrim(double opacity)
    {
        _compositionVideoHost?.SetDimOpacity(opacity);

        double dim = opacity <= 0.01 ? 0.0 : Math.Clamp(opacity, 0.0, 0.95);

        // When an animated shader is active, fold dimming into its single pixel pass to eliminate the full-screen scrim blend.
        if (_shaderDriver.ActiveEffect is { } activeShader)
        {
            activeShader.DimScale = 1.0 - dim;
            if (_wallpaperScrim != null)
            {
                _wallpaperScrim.Background = System.Windows.Media.Brushes.Transparent;
                _wallpaperScrim.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (_wallpaperScrim == null) return;

        _wallpaperScrim.Visibility = Visibility.Visible;
        if (dim <= 0.0)
        {
            _wallpaperScrim.Background = System.Windows.Media.Brushes.Transparent;
            return;
        }

        byte alpha = (byte)(255 * dim);
        var scrimBrush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        scrimBrush.Freeze();
        _wallpaperScrim.Background = scrimBrush;
    }

    /// <summary>
    /// Bakes the static wallpaper host (image + scrim) into a single GPU texture. Without it WPF
    /// re-samples the full-window bitmap with Linear scaling and re-blends the scrim on every
    /// scroll frame. Translating and fading CustomWallpaperHost moves/fades the baked GPU quad
    /// with zero cache re-bake.
    /// </summary>
    private double GetPhysicalWindowWidth()
    {
        double logicalWidth = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
        double dpiScaleX = PresentationSource.FromVisual(_window)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        return logicalWidth * (dpiScaleX > 0 ? dpiScaleX : 1.0);
    }

    private void AttachWallpaperLayerCache()
    {
        if (_wallpaperImage != null) _wallpaperImage.CacheMode = null;

        if (_customWallpaperHost == null || _wallpaperImage?.Source is not BitmapSource)
        {
            ClearWallpaperLayerCache();
            return;
        }

        double targetScale = GetPhysicalWindowWidth() > 2560.0 ? 0.5 : 1.0;
        if (_customWallpaperHost.CacheMode is BitmapCache existing &&
            Math.Abs(existing.RenderAtScale - targetScale) <= 0.001)
        {
            WallpaperLayerCached = true;
            return;
        }

        _customWallpaperHost.CacheMode = new BitmapCache
        {
            RenderAtScale = targetScale,
            SnapsToDevicePixels = false,
            EnableClearType = false
        };
        WallpaperLayerCached = _customWallpaperHost.CacheMode != null;
    }

    private bool IsAnimatedBackdropActive =>
        _shaderDriver.ActiveEffect != null ||
        _compositionVideoHost is { IsActive: true } ||
        _wallpaperVideo is { Visibility: Visibility.Visible, Source: not null };

    private void AttachShader(MetroShaderEffect effect)
    {
        _shaderDriver.Attach(effect);
        SyncContentScrollViewerCache();
        ApplyScrim(_settingsProvider().WallpaperDimOpacity);
    }

    private void DetachShader()
    {
        _shaderDriver.Detach();
        SyncContentScrollViewerCache();
        ApplyScrim(_settingsProvider().WallpaperDimOpacity);
    }

    private void SyncContentScrollViewerCache()
    {
        if (_contentScrollViewer == null) return;

        if (IsAnimatedBackdropActive)
        {
            if (_contentScrollViewer.CacheMode is BitmapCache) return;

            // Caching the viewport ScrollViewer prevents per-frame ScrollContentPresenter/scrollbar traversal over animated backdrops (shaders/video).
            _contentScrollViewer.CacheMode = new BitmapCache
            {
                RenderAtScale = 1.0,
                EnableClearType = false,
                SnapsToDevicePixels = true
            };
        }
        else if (_contentScrollViewer.CacheMode != null)
        {
            _contentScrollViewer.CacheMode = null;
        }
    }

    private void ClearWallpaperLayerCache()
    {
        if (_wallpaperImage != null) _wallpaperImage.CacheMode = null;
        if (_customWallpaperHost != null) _customWallpaperHost.CacheMode = null;
        WallpaperLayerCached = _customWallpaperHost?.CacheMode != null;
    }

    private void ClearStaticWallpaperImage()
    {
        ClearWallpaperLayerCache();
        _blurredCacheSource = null;
        _blurredCacheBrush = null;
        if (_wallpaperImage != null)
        {
            _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
            _wallpaperImage.Opacity = 1.0;
            _wallpaperImage.Effect = null;
            _wallpaperImage.Source = null;
            _wallpaperImage.Visibility = Visibility.Collapsed;
        }
    }

    private void ResetCustomWallpaperHost(bool resetVideoTransform = true)
    {
        ClearWallpaperLayerCache();
        if (_customWallpaperHost != null)
        {
            _customWallpaperHost.BeginAnimation(UIElement.OpacityProperty, null);
            _customWallpaperHost.Opacity = 1.0;
            if (_customWallpaperHost is Panel hostPanel) hostPanel.Background = null;
            ResetHostParallax();
        }
        if (_shaderHost != null)
        {
            _shaderHost.BeginAnimation(UIElement.OpacityProperty, null);
            _shaderHost.Opacity = 1.0;
            _shaderHost.Width = double.NaN;
            _shaderHost.Height = double.NaN;
            _shaderHost.LayoutTransform = Transform.Identity;
            _shaderHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            _shaderHost.VerticalAlignment = VerticalAlignment.Stretch;
            Panel.SetZIndex(_shaderHost, 0);
            if (_shaderHost is System.Windows.Shapes.Shape shape) shape.Fill = Brushes.Black;
        }
        if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
        if (resetVideoTransform && _wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
    }

    private void ResetHostParallax()
    {
        if (_customWallpaperHost == null) return;
        _customWallpaperHost.Margin = new Thickness(0);
        if (_hostTranslateTransform != null)
        {
            _hostTranslateTransform.Y = 0;
        }
        else if (_customWallpaperHost.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
        {
            existing.Y = 0;
        }
    }

    private TranslateTransform? GetOrCreateHostTranslateTransform()
    {
        if (_customWallpaperHost == null) return null;
        if (_hostTranslateTransform != null && ReferenceEquals(_customWallpaperHost.RenderTransform, _hostTranslateTransform))
        {
            return _hostTranslateTransform;
        }

        if (_customWallpaperHost.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
        {
            _hostTranslateTransform = existing;
            return existing;
        }

        _hostTranslateTransform = new TranslateTransform();
        _customWallpaperHost.RenderTransform = _hostTranslateTransform;
        return _hostTranslateTransform;
    }

    public static BitmapImage? LoadOptimizedBitmap(string path, int decodeWidth = 1920)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (decodeWidth > 0)
            {
                bitmap.DecodePixelWidth = decodeWidth;
            }
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "BackdropManager.CreateFrozenBitmap");
            return null;
        }
    }

    public static string? GetActiveDesktopWallpaperPath()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string transcoded = Path.Combine(appData, @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (File.Exists(transcoded))
            {
                return transcoded;
            }

            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? regPath = key?.GetValue("WallPaper") as string;
            if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath))
            {
                return regPath;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "BackdropManager.GetActiveDesktopWallpaperPath");
        }

        return null;
    }

    public static string GetMissingCodecMessage(string path) =>
        "This video format is not supported. Try an .mp4 video instead.";

    private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_window.IsVisible) SyncSlideshowTimer(_settingsProvider());
        else _slideshowTimer?.Stop();
    }

    private void SyncSlideshowTimer(AppSettings settings)
    {
        TimeSpan remaining = _window.IsVisible ? GetSlideshowRemaining(settings, DateTime.UtcNow) : Timeout.InfiniteTimeSpan;
        if (remaining == Timeout.InfiniteTimeSpan)
        {
            _slideshowTimer?.Stop();
            return;
        }

        _slideshowTimer ??= CreateSlideshowTimer();
        _slideshowTimer.Stop();
        _slideshowTimer.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1);
        _slideshowTimer.Start();
    }

    private DispatcherTimer CreateSlideshowTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, _window.Dispatcher);
        timer.Tick += OnSlideshowTimerTick;
        return timer;
    }

    private void OnSlideshowTimerTick(object? sender, EventArgs e)
    {
        _slideshowTimer?.Stop();
        if (_window.IsVisible) AdvanceSlideshow();
    }

    private bool TryActivateVideoWallpaper(
        string imagePath,
        AppSettings settings,
        bool muteVideoPlayer,
        bool holdForAudio,
        bool startPaused = false,
        bool keepLoadingShader = false,
        IReadOnlyDictionary<string, string>? httpHeaders = null,
        string? fileExtension = null,
        bool isLiveSegmentStream = false,
        LiveSegmentStitcher.LiveSequenceAnchor? liveAnchor = null)
    {
        // Overlay shader effects (e.g. RainyGlass) run on the WPF MediaElement visual tree.
        if (MetroShaderEffect.IsOverlayEffectSupported(settings.WallpaperOverlayEffect))
        {
            return false;
        }

        if (_compositionVideoHost == null)
        {
            _compositionVideoHost = new CompositionVideoBackdropHost(_window, OnCompositionVideoFailed)
            {
                MediaEndedOverride = _mediaEngine.HandleMediaEnded
            };
            _compositionVideoHost.SetLoopSuppressed(_mediaEngine.IsShuffleEnabled);
            _compositionVideoHost.VideoOpened += OnCompositionVideoOpened;
            _compositionVideoHost.BufferingStateChanged += OnCompositionVideoBufferingChanged;
        }

        _compositionVideoHost.SetVolume(muteVideoPlayer ? 0.0 : _mediaEngine.Volume);
        _compositionVideoHost.SetAudioBufferingHold(holdForAudio);
        bool parallaxEnabled = SupportsParallax(settings.BackdropType) && settings.WallpaperParallax && _contentScrollViewer != null;
        if (!_compositionVideoHost.TryShowVideo(imagePath, settings.WallpaperDimOpacity, parallaxEnabled, GetParallaxRatio(), muteVideoPlayer, startPaused, _mediaEngine.IsLive, _mediaEngine.IsAudioOnly, httpHeaders, fileExtension, isLiveSegmentStream, liveAnchor))
        {
            _compositionVideoHost.SetAudioBufferingHold(false);
            return false;
        }

        _currentLoadedWallpaperPath = imagePath;
        _mediaEngine.SetActiveLoadedVideoUrl(imagePath);
        StopWpfWallpaperVideoElement();
        if (!keepLoadingShader && !_mediaEngine.IsAudioOnly)
        {
            ClearStaticWallpaperImage();
            ResetCustomWallpaperHost();
            if (_customWallpaperHost != null)
            {
                _customWallpaperHost.Visibility = Visibility.Collapsed;
            }
        }
        if (_rootGrid != null)
        {
            _rootGrid.Background = System.Windows.Media.Brushes.Transparent;
        }
        SyncContentScrollViewerCache();
        return true;
    }

    private bool ActivateVideoWallpaper(
        string videoSource,
        AppSettings settings,
        bool showToastOnError,
        string? audioUrl = null,
        bool isLive = false,
        bool preservePlaybackState = false,
        IReadOnlyDictionary<string, string>? videoHeaders = null,
        string? videoFileExtension = null,
        IReadOnlyDictionary<string, string>? audioHeaders = null,
        string? audioFileExtension = null,
        bool isLiveSegmentStream = false)
    {
        if (_isDisposed)
        {
            return false;
        }

        bool isOnlineVideo = IsOnlineVideoBackdrop(settings.BackdropType);
        if (!isOnlineVideo)
        {
            _mediaEngine.ClearPendingRestore();
            _mediaEngine.ClearQualityState();
        }

        ProxyLeaseState? previousVideoLease = _mediaEngine.VideoProxyLease;
        ProxyLeaseState? previousAudioLease = _mediaEngine.AudioProxyLease;
        ProxyLeaseState? nextVideoLease = null;
        ProxyLeaseState? nextAudioLease = null;
        LocalMediaHeaderProxy.ProxyStreamLease? obsoleteVideoLease = null;
        LocalMediaHeaderProxy.ProxyStreamLease? obsoleteAudioLease = null;
        bool skipVideoProxyForRing = false;
        LiveSegmentStitcher.LiveSequenceAnchor? liveAnchor = null;
        string? effectiveVideoSource;
        string? effectiveAudioUrl;

        try
        {
            bool isLiveAudioSegmentStream = isLiveSegmentStream &&
                                            !string.IsNullOrWhiteSpace(audioUrl) &&
                                            !string.Equals(audioFileExtension, "m3u8", StringComparison.OrdinalIgnoreCase) &&
                                            !audioUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            liveAnchor =
                isLiveSegmentStream && isLiveAudioSegmentStream
                    ? new LiveSegmentStitcher.LiveSequenceAnchor()
                    : null;

            skipVideoProxyForRing =
                !MetroShaderEffect.IsOverlayEffectSupported(settings.WallpaperOverlayEffect) &&
                (CompositionVideoBackdropHost.ShouldUseRingBuffer(videoSource, isLive, _mediaEngine.IsAudioOnly) ||
                 CompositionVideoBackdropHost.ShouldUseLiveSegmentStream(videoSource, isLive, _mediaEngine.IsAudioOnly, isLiveSegmentStream));
            if (skipVideoProxyForRing)
            {
                effectiveVideoSource = videoSource.Trim();
                obsoleteVideoLease = previousVideoLease?.Lease;
            }
            else
            {
                (effectiveVideoSource, nextVideoLease, obsoleteVideoLease) =
                    OnlineMediaEngine.PrepareProxyTarget(videoSource, videoHeaders, videoFileExtension, isLiveSegmentStream, previousVideoLease, liveAnchor);
            }
            if (string.IsNullOrEmpty(effectiveVideoSource))
            {
                return false;
            }

            (effectiveAudioUrl, nextAudioLease, obsoleteAudioLease) =
                OnlineMediaEngine.PrepareProxyTarget(audioUrl, audioHeaders, audioFileExtension, isLiveAudioSegmentStream, previousAudioLease, liveAnchor);
        }
        catch
        {
            OnlineMediaEngine.DisposeUncommittedLeases(nextVideoLease, previousVideoLease, nextAudioLease, previousAudioLease);
            throw;
        }

        bool hasSplitAudio = !string.IsNullOrWhiteSpace(effectiveAudioUrl);
        string? trimmedAudioUrl = hasSplitAudio ? effectiveAudioUrl!.Trim() : null;
        bool effectiveMuted = isOnlineVideo && _mediaEngine.IsMuted;
        bool muteVideoPlayer = hasSplitAudio || effectiveMuted;
        bool sameSplitAudio = hasSplitAudio &&
                              string.Equals(_mediaEngine.CurrentAudioStreamUrl, trimmedAudioUrl, StringComparison.OrdinalIgnoreCase) &&
                              _mediaEngine.AudioSync is { HasSource: true };
        bool holdForAudio = hasSplitAudio && !effectiveMuted && (!sameSplitAudio || _mediaEngine.IsHoldingVideoForAudio);
        bool startPaused = preservePlaybackState && _mediaEngine.PendingRestorePaused;

        _mediaEngine.BeginActivation(trimmedAudioUrl, isLive, startPaused, hasSplitAudio, effectiveMuted);
        if (!hasSplitAudio)
        {
            _mediaEngine.ClearAudioProxyLeaseReferenceIfSame(previousAudioLease);
            OnlineMediaEngine.DisposeProxyLease(obsoleteAudioLease);
            obsoleteAudioLease = null;
        }

        if (!isOnlineVideo)
        {
            _mediaEngine.SetLocalVideoLog(videoSource);
        }

        bool keepLoadingShader = isOnlineVideo && _shaderDriver.ActiveEffect is { ShaderName: "VideoLoading" };
        if (!keepLoadingShader)
        {
            DetachShader();
        }
        if (TryActivateVideoWallpaper(effectiveVideoSource, settings, muteVideoPlayer, holdForAudio, startPaused, keepLoadingShader, httpHeaders: videoHeaders, fileExtension: videoFileExtension, isLiveSegmentStream: isLiveSegmentStream, liveAnchor: liveAnchor))
        {
            SyncCompositionLoopTracking();
            if (hasSplitAudio && _compositionVideoHost != null)
            {
                _mediaEngine.ConfigureAudioSync(
                    trimmedAudioUrl,
                    isLive,
                    effectiveMuted,
                    isVideoPaused: startPaused,
                    () => (_compositionVideoHost.Position, _compositionVideoHost.CanSeek),
                    () => _compositionVideoHost.IsOpeningOrBuffering,
                    _compositionVideoHost.SetAudioBufferingHold);
            }
            _mediaEngine.CommitProxyLeases(nextVideoLease, nextAudioLease, obsoleteVideoLease, obsoleteAudioLease);
            _mediaEngine.SyncDriftHeartbeat();
            _mediaEngine.NotifyStateChanged();
            return true;
        }
        if (keepLoadingShader)
        {
            DetachShader();
            if (_shaderHost != null)
            {
                _shaderHost.Effect = null;
                _shaderHost.Visibility = Visibility.Collapsed;
            }
        }
        if (_wallpaperVideo == null || _customWallpaperHost == null)
        {
            _compositionVideoHost?.StopAndHide();
            OnlineMediaEngine.DisposeUncommittedLeases(nextVideoLease, previousVideoLease, nextAudioLease, previousAudioLease);
            _mediaEngine.ClearAudioOnNoHost();
            VideoWallpaperLog.Warn("Route", "NoHost", $"source={VideoWallpaperLog.SummarizeUrl(videoSource)}");
            return false;
        }

        string fallbackReason = MetroShaderEffect.IsOverlayEffectSupported(settings.WallpaperOverlayEffect)
            ? $"overlay:{settings.WallpaperOverlayEffect}"
            : "CompositionFailed";
        VideoWallpaperLog.Info("Route", "Fallback", $"host=WpfMediaElement  reason={fallbackReason}  source={VideoWallpaperLog.SummarizeUrl(videoSource)}");

        // Fallback to WPF MediaElement when overlay shader effects are enabled or Composition fails.
        if (skipVideoProxyForRing && nextVideoLease is null)
        {
            (effectiveVideoSource, nextVideoLease, obsoleteVideoLease) =
                OnlineMediaEngine.PrepareProxyTarget(videoSource, videoHeaders, videoFileExtension, isLiveSegmentStream, previousVideoLease, liveAnchor);
            if (string.IsNullOrEmpty(effectiveVideoSource))
            {
                OnlineMediaEngine.DisposeUncommittedLeases(nextVideoLease, previousVideoLease, nextAudioLease, previousAudioLease);
                return false;
            }
        }
        _compositionVideoHost?.StopAndHide();
        if (_compositionVideoHost != null)
        {
            _compositionVideoHost.VideoLooped -= OnCompositionVideoLooped;
        }
        _wallpaperVideo.IsMuted = muteVideoPlayer;
        _wallpaperVideo.Volume = muteVideoPlayer ? 0.0 : _mediaEngine.Volume;
        _isWpfVideoPausedByHost = startPaused;

        if (string.Equals(_currentLoadedWallpaperPath, effectiveVideoSource, StringComparison.OrdinalIgnoreCase) &&
            _wallpaperVideo.Source != null && _wallpaperVideo.Visibility == Visibility.Visible)
        {
            ClearStaticWallpaperImage();
            ResetCustomWallpaperHost(resetVideoTransform: false);
            _customWallpaperHost.Visibility = Visibility.Visible;
            UpdateWallpaperParallax();
            ApplyWallpaperOverlayEffect(_wallpaperVideo, settings);
            if (hasSplitAudio)
            {
                ConfigureWpfAudioSync(trimmedAudioUrl, isLive, effectiveMuted);
            }
            _mediaEngine.CommitProxyLeases(nextVideoLease, nextAudioLease, obsoleteVideoLease, obsoleteAudioLease);
            if (startPaused || _mediaEngine.IsHoldingVideoForAudio)
            {
                Safe.TryIgnore(() => _wallpaperVideo.Pause(), "BackdropManager.WpfVideoReusePaused");
            }
            _mediaEngine.SyncDriftHeartbeat();
            return true;
        }

        ClearStaticWallpaperImage();
        ResetCustomWallpaperHost(resetVideoTransform: false);

        try
        {
            _currentLoadedWallpaperPath = effectiveVideoSource;
            _mediaEngine.SetActiveLoadedVideoUrl(effectiveVideoSource);
            _isWpfVideoOpened = false;
            _isWpfVideoBuffering = false;
            string? previousUrl = _wallpaperVideo.Source?.OriginalString;
            var uri = new Uri(effectiveVideoSource, UriKind.Absolute);
            if (!Equals(_wallpaperVideo.Source, uri))
            {
                WinInetVideoCacheCleaner.Acquire(effectiveVideoSource);
                _wallpaperVideo.Source = uri;
                if (!string.Equals(previousUrl, effectiveVideoSource, StringComparison.OrdinalIgnoreCase))
                {
                    WinInetVideoCacheCleaner.ReleaseAndEvict(previousUrl);
                }
            }
            _wallpaperVideo.Visibility = Visibility.Visible;
            _customWallpaperHost.Visibility = Visibility.Visible;
            UpdateWallpaperParallax();
            ApplyWallpaperOverlayEffect(_wallpaperVideo, settings);
            _wallpaperVideo.Play();
            if (hasSplitAudio)
            {
                ConfigureWpfAudioSync(trimmedAudioUrl, isLive, effectiveMuted);
            }
            _mediaEngine.CommitProxyLeases(nextVideoLease, nextAudioLease, obsoleteVideoLease, obsoleteAudioLease);
            if (startPaused || _mediaEngine.IsHoldingVideoForAudio)
            {
                Safe.TryIgnore(() => _wallpaperVideo.Pause(), "BackdropManager.WpfVideoStartPaused");
            }
            _mediaEngine.SyncDriftHeartbeat();
            SyncContentScrollViewerCache();
            _mediaEngine.NotifyStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            VideoWallpaperLog.Error(ex, "BackdropManager.LoadWallpaperVideo", "Route", "Failed", $"WpfMediaElement failed  source={VideoWallpaperLog.SummarizeUrl(videoSource)}");
            _currentLoadedWallpaperPath = null;
            _mediaEngine.SetActiveLoadedVideoUrl(null);
            TeardownWallpaperVideo();
            OnlineMediaEngine.DisposeUncommittedLeases(nextVideoLease, previousVideoLease, nextAudioLease, previousAudioLease);
            if (showToastOnError)
            {
                _toastAction(GetMissingCodecMessage(videoSource), true);
            }
            return false;
        }
    }

    private void ConfigureWpfAudioSync(string? audioUrl, bool isLive, bool isMuted)
    {
        if (_wallpaperVideo == null) return;
        _mediaEngine.ConfigureAudioSync(
            audioUrl,
            isLive,
            isMuted,
            _isWpfVideoPausedByHost,
            () => (_wallpaperVideo.Position, _wallpaperVideo.NaturalDuration.HasTimeSpan),
            () => !_isWpfVideoOpened || _isWpfVideoBuffering,
            SetWpfVideoAudioHold);
    }

    private void SetWpfVideoAudioHold(bool hold)
    {
        if (_wallpaperVideo == null || _wallpaperVideo.Visibility != Visibility.Visible || _wallpaperVideo.Source == null)
        {
            return;
        }

        if (hold)
        {
            Safe.TryIgnore(() => _wallpaperVideo.Pause(), "BackdropManager.WpfVideoAudioHold");
        }
        else if (!_isWpfVideoPausedByHost)
        {
            Safe.TryIgnore(() => _wallpaperVideo.Play(), "BackdropManager.WpfVideoAudioRelease");
        }
    }

    private void SyncCompositionLoopTracking()
    {
        if (_compositionVideoHost == null) return;
        _compositionVideoHost.VideoLooped -= OnCompositionVideoLooped;
        if (_compositionVideoHost.IsActive && _mediaEngine.CurrentAudioStreamUrl != null && !_mediaEngine.IsMuted && !_mediaEngine.IsLive)
        {
            _compositionVideoHost.VideoLooped += OnCompositionVideoLooped;
        }
    }

    private void OnShuffleChanged(bool enabled) => _compositionVideoHost?.SetLoopSuppressed(enabled);

    private void OnCompositionVideoOpened()
    {
        _mediaEngine.ResetShuffleSkipCount();
        _mediaEngine.ApplyPendingRestore();
        _mediaEngine.NotifyVideoOpened();
        if (_compositionVideoHost is { } host)
        {
            _mediaEngine.EmitPendingPlaybackCard(
                "Composition",
                host.LastNaturalWidth,
                host.LastNaturalHeight,
                host.LastDurationText,
                host.LastCanSeek,
                host.LastOpenElapsedMs);
        }
        FadeOutVideoLoadingShader();
        _mediaEngine.NotifyStateChanged();
    }

    private void StartOnlineVideoLoadingShader()
    {
        if (_customWallpaperHost == null || _shaderHost == null) return;
        if (!BackdropShaderDriver.IsHardwareAccelerated && !_shaderDriver.BypassHardwareTierCheck) return;
        if (MetroShaderEffect.TryCreate("VideoLoading") is not { } shader) return;

        TeardownWallpaperVideo();
        ClearStaticWallpaperImage();
        ResetCustomWallpaperHost();

        var accent = SystemAccentColorService.CurrentAccentColor;
        shader.AtmosphereColor = new System.Windows.Media.Media3D.Point4D(
            accent.R / 255.0, accent.G / 255.0, accent.B / 255.0, 1.0);

        if (_customWallpaperHost is Panel hostPanel) hostPanel.Background = FallbackDarkBrush;
        _customWallpaperHost.Visibility = Visibility.Visible;

        _shaderHost.Width = 360;
        _shaderHost.Height = 360;
        _shaderHost.LayoutTransform = LoadingSupersampleTransform;
        _shaderHost.HorizontalAlignment = HorizontalAlignment.Center;
        _shaderHost.VerticalAlignment = VerticalAlignment.Center;
        Panel.SetZIndex(_shaderHost, 10);
        if (_shaderHost is System.Windows.Shapes.Shape shape) shape.Fill = Brushes.Transparent;
        _shaderHost.Visibility = Visibility.Visible;
        _shaderHost.Effect = shader;
        AttachShader(shader);
    }

    private void FadeOutVideoLoadingShader()
    {
        if (_shaderDriver.ActiveEffect is not { ShaderName: "VideoLoading" } || _customWallpaperHost == null) return;

        if (_mediaEngine.IsAudioOnly)
        {
            // Keep CustomWallpaperHost visible for audio-only tracks so the album-art wallpaper stays shown.
            DetachShader();
            if (_shaderHost != null)
            {
                _shaderHost.Effect = null;
                _shaderHost.Visibility = Visibility.Collapsed;
            }
            ResetCustomWallpaperHost();
            _customWallpaperHost.Visibility = Visibility.Visible;
            UpdateWallpaperParallax();
            return;
        }

        int gen = _wallpaperLoadGeneration;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(250));
        anim.Completed += (_, _) =>
        {
            if (_isDisposed || gen != _wallpaperLoadGeneration) return;
            DetachShader();
            if (_shaderHost != null)
            {
                _shaderHost.Effect = null;
                _shaderHost.Visibility = Visibility.Collapsed;
            }
            ResetCustomWallpaperHost();
            if (!_mediaEngine.IsAudioOnly)
            {
                _customWallpaperHost.Visibility = Visibility.Collapsed;
            }
        };
        _customWallpaperHost.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void OnCompositionVideoBufferingChanged(bool isBuffering) => _mediaEngine.NotifyVideoBuffering(isBuffering);

    private void OnCompositionVideoLooped(TimeSpan position) => _mediaEngine.NotifyVideoLooped(position);

    private async Task LoadAudioCoverWallpaperAsync(string? thumbnailUrl, double dimOpacity, int generation, CancellationToken ct, string? title = null, string? artist = null)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl)) return;

        BitmapImage? cover = await OnlineVideoThumbnailCache
            .GetInMemoryAsync(thumbnailUrl, decodeWidth: 800, ct)
            .ConfigureAwait(true);
        if (cover == null || _wallpaperImage == null || ct.IsCancellationRequested || generation != _wallpaperLoadGeneration || !_mediaEngine.IsAudioOnly)
        {
            return;
        }

        double w = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = _window.ActualHeight > 0 ? _window.ActualHeight : SystemParameters.PrimaryScreenHeight;
        _wallpaperImage.Effect = null;
        _wallpaperImage.Source = ComposeAlbumArtWallpaper(cover, w, h, title, artist);
        _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
        _wallpaperImage.Opacity = 1.0;
        _wallpaperImage.Visibility = Visibility.Visible;
        ApplyScrim(dimOpacity);
        if (_customWallpaperHost != null)
        {
            _customWallpaperHost.Visibility = Visibility.Visible;
        }
        UpdateWallpaperParallax();
        AttachWallpaperLayerCache();
        FadeOutVideoLoadingShader();
    }

    private static readonly SolidColorBrush AudioCoverVignetteBrush = CreateFrozenBrush(Color.FromArgb(0x55, 0, 0, 0));
    private static readonly RadialGradientBrush AudioCoverRadialVignetteBrush = CreateAudioRadialVignetteBrush();
    private static readonly SolidColorBrush AudioCoverGhostBrush = CreateFrozenBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush AudioCoverTitleBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush AudioCoverArtistBrush = CreateFrozenBrush(Color.FromArgb(0xD8, 0xD8, 0xE2, 0xEC));
    private static readonly Typeface AudioDisplayLightTypeface = new(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Light, FontStretches.Normal);
    private static readonly RenderTargetBitmap AudioCoverSoftShadow = BakeSoftCoverShadow();

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static RenderTargetBitmap BakeSoftCoverShadow()
    {
        const int size = 160;
        const double pad = 40.0;
        var visual = new DrawingVisual
        {
            Effect = new BlurEffect { Radius = 26, RenderingBias = RenderingBias.Quality }
        };
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(CreateFrozenBrush(Color.FromArgb(0xA8, 0, 0, 0)), null, new Rect(pad, pad, size - pad * 2, size - pad * 2));
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static RadialGradientBrush CreateAudioRadialVignetteBrush()
    {
        var brush = new RadialGradientBrush(Color.FromArgb(0x00, 0, 0, 0), Color.FromArgb(0x7A, 0, 0, 0))
        {
            Center = new Point(0.5, 0.48),
            GradientOrigin = new Point(0.5, 0.48),
            RadiusX = 0.72,
            RadiusY = 0.78
        };
        brush.Freeze();
        return brush;
    }

    private static RenderTargetBitmap BakeSmoothBlurredBackdrop(BitmapSource cover)
    {
        const int bw = 180;
        int bh = Math.Max(1, (int)Math.Round(bw * cover.PixelHeight / Math.Max(1.0, cover.PixelWidth)));
        const double pad = 24.0;

        var visual = new DrawingVisual
        {
            Effect = new BlurEffect { Radius = 18, RenderingBias = RenderingBias.Performance }
        };
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.Linear);
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(cover, new Rect(-pad, -pad, bw + pad * 2, bh + pad * 2));
        }

        var rtb = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static FormattedText CreateAudioText(string text, Typeface typeface, double fontSize, Brush brush, double maxWidth, int maxLines) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, brush, 1.0)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = maxLines,
            Trimming = TextTrimming.CharacterEllipsis
        };

    internal static DrawingImage ComposeAlbumArtWallpaper(BitmapSource cover, double width, double height, string? title = null, string? artist = null)
    {
        double w = Math.Max(320, width);
        double h = Math.Max(200, height);
        var bounds = new Rect(0, 0, w, h);

        BitmapSource blurredBg = BakeSmoothBlurredBackdrop(cover);

        double imgRatio = cover.PixelWidth / Math.Max(1.0, (double)cover.PixelHeight);
        double viewRatio = w / h;
        double fillW = imgRatio > viewRatio ? h * imgRatio : w;
        double fillH = imgRatio > viewRatio ? h : w / imgRatio;
        var fillRect = new Rect((w - fillW) * 0.5, (h - fillH) * 0.5, fillW, fillH);

        string cleanTitle = (title ?? string.Empty).Trim().ToLowerInvariant();
        string cleanArtist = (artist ?? string.Empty).Trim().ToLowerInvariant();
        bool hasText = cleanTitle.Length > 0 || cleanArtist.Length > 0;

        double coverSize = Math.Min(w, h) * (hasText ? 0.36 : 0.54);
        double gap = w * 0.036;
        double maxTextW = Math.Clamp(w * 0.42, 180.0, 620.0);

        double titleFontSize = Math.Clamp(h * 0.056, 22.0, 62.0);
        FormattedText? titleFt = cleanTitle.Length > 0
            ? new FormattedText(cleanTitle, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, AudioDisplayLightTypeface, titleFontSize, AudioCoverTitleBrush, 1.0)
            {
                MaxTextWidth = maxTextW,
                MaxLineCount = 2,
                LineHeight = titleFontSize * 1.08,
                Trimming = TextTrimming.CharacterEllipsis
            }
            : null;
        FormattedText? artistFt = cleanArtist.Length > 0
            ? CreateAudioText(cleanArtist, AudioDisplayLightTypeface, Math.Clamp(h * 0.028, 14.0, 30.0), AudioCoverArtistBrush, maxTextW, maxLines: 1)
            : null;

        double textW = hasText
            ? Math.Max(titleFt?.WidthIncludingTrailingWhitespace ?? 0, artistFt?.WidthIncludingTrailingWhitespace ?? 0)
            : 0;
        double totalGroupW = hasText ? coverSize + gap + textW : coverSize;
        double coverX = (w - totalGroupW) * 0.5;
        double coverY = (h - coverSize) * 0.5;
        var coverRect = new Rect(coverX, coverY, coverSize, coverSize);

        var group = new DrawingGroup
        {
            ClipGeometry = new RectangleGeometry(bounds)
        };
        RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = group.Open())
        {
            dc.DrawImage(blurredBg, fillRect);
            dc.DrawRectangle(AudioCoverVignetteBrush, null, bounds);
            dc.DrawRectangle(AudioCoverRadialVignetteBrush, null, bounds);

            // Subtle Zune-style ghost artist watermark behind the cover/text pair
            if (cleanArtist.Length > 0)
            {
                var ghostFt = new FormattedText(cleanArtist, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    AudioDisplayLightTypeface, Math.Clamp(h * 0.28, 72.0, 260.0), AudioCoverGhostBrush, 1.0);
                dc.DrawText(ghostFt, new Point(-w * 0.015, h * 0.04));
            }

            // True smooth blurred shadow (zero hard stepped borders) + sharp cover art
            double shadowPad = coverSize * 0.5;
            dc.DrawImage(AudioCoverSoftShadow, new Rect(
                coverRect.X - shadowPad,
                coverRect.Y - shadowPad + coverSize * 0.06,
                coverRect.Width + shadowPad * 2,
                coverRect.Height + shadowPad * 2));
            dc.DrawImage(cover, coverRect);

            if (hasText)
            {
                double lineGap = titleFt is not null && artistFt is not null ? Math.Clamp(h * 0.004, 2.0, 5.0) : 0;
                double textH = (titleFt?.Height ?? 0) + lineGap + (artistFt?.Height ?? 0);
                double tx = coverRect.Right + gap;
                double ty = coverRect.Y + (coverSize - textH) * 0.5;

                if (titleFt is not null)
                {
                    dc.DrawText(titleFt, new Point(tx, ty));
                    ty += titleFt.Height + lineGap;
                }
                if (artistFt is not null)
                {
                    dc.DrawText(artistFt, new Point(tx, ty));
                }
            }
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private void OnCompositionVideoFailed(string failedPath, string errorMessage) =>
        HandleVideoPlaybackFailed(failedPath, errorMessage);

    public void HandleVideoPlaybackFailed(string failedPath, string errorMessage)
    {
        VideoWallpaperLog.Error(
            new InvalidOperationException(errorMessage),
            "BackdropManager.CompositionVideoFailed",
            "Playback",
            "Failed",
            errorMessage,
            $"source={VideoWallpaperLog.SummarizeUrl(failedPath)}");

        var settings = _settingsProvider();
        bool isOnlineVideo = IsOnlineVideoBackdrop(settings.BackdropType);
        string? activeUrl = isOnlineVideo ? settings.OnlineVideoUrl?.Trim() : null;
        TimeSpan? savedPos = null;
        bool wasPaused = false;
        if (isOnlineVideo && !string.IsNullOrEmpty(activeUrl))
        {
            (savedPos, wasPaused) = _mediaEngine.CaptureFailureRestoreState(
                activeUrl,
                _compositionVideoHost?.LastPlaybackPosition ?? TimeSpan.Zero);
        }

        _currentLoadedWallpaperPath = null;
        _mediaEngine.SetActiveLoadedVideoUrl(null);
        DetachShader();
        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }
        ResetCustomWallpaperHost();
        if (_customWallpaperHost != null) _customWallpaperHost.Visibility = Visibility.Collapsed;
        TeardownWallpaperVideo();

        if (isOnlineVideo)
        {
            if (_rootGrid != null)
            {
                _rootGrid.Background = FallbackDarkBrush;
            }

            OnlineVideoRetryAction retryAction = _mediaEngine.ResolveRetry(
                activeUrl,
                DateTime.UtcNow,
                OnlineMediaEngine.GetEffectiveOnlineVideoHeight(settings, activeUrl));
            if (retryAction != OnlineVideoRetryAction.None && !string.IsNullOrEmpty(activeUrl))
            {
                _mediaEngine.SetPendingRestore(activeUrl, savedPos, wasPaused);
                VideoWallpaperLog.Info(
                    "Playback",
                    "Retry",
                    $"retrying OnlineVideo{(retryAction == OnlineVideoRetryAction.FallbackTo1080p ? " (1080p fallback)" : " (same height)")}  url={VideoWallpaperLog.SummarizeUrl(activeUrl)}");
                if (retryAction == OnlineVideoRetryAction.RetrySameHeight)
                {
                    if (errorMessage.Contains("0xC00D2EE7", StringComparison.OrdinalIgnoreCase))
                    {
                        OnlineVideoResolver.Instance.PreferDefaultClientFallback(activeUrl);
                    }
                    OnlineVideoResolver.Instance.Invalidate(activeUrl);
                }
                ApplyConfiguredBackdrop(force: true);
            }
            else
            {
                if (!string.IsNullOrEmpty(activeUrl))
                {
                    OnlineVideoResolver.Instance.PreferDefaultClientFallback(activeUrl);
                    OnlineVideoResolver.Instance.Invalidate(activeUrl);
                }
                if (_mediaEngine.TrySkipDeadShuffleLink())
                {
                    return;
                }
                VideoWallpaperLog.Warn("Playback", "Retry", $"skipped (cooldown/already retried)  url={VideoWallpaperLog.SummarizeUrl(settings.OnlineVideoUrl)}");
                _toastAction("Couldn't play this online video. Try again later.", true);
            }
            return;
        }

        if (_rootGrid != null && IsStaticWallpaper(settings.BackdropType))
        {
            _rootGrid.Background = FallbackDarkBrush;
        }
        _toastAction(GetMissingCodecMessage(failedPath), true);
    }

    public void Dispose()
    {
        _isDisposed = true;
        _mediaEngine.ShuffleChanged -= OnShuffleChanged;
        SettingsService.Instance.SettingChanged -= OnSettingChanged;
        _window.IsVisibleChanged -= OnWindowIsVisibleChanged;
        _slideshowTimer?.Stop();
        if (_slideshowTimer != null)
        {
            _slideshowTimer.Tick -= OnSlideshowTimerTick;
            _slideshowTimer = null;
        }
        CancelPendingWallpaperLoad();
        TeardownWallpaperVideo();
        _mediaEngine.Dispose();
        if (_compositionVideoHost != null)
        {
            _compositionVideoHost.VideoOpened -= OnCompositionVideoOpened;
            _compositionVideoHost.BufferingStateChanged -= OnCompositionVideoBufferingChanged;
            _compositionVideoHost.VideoLooped -= OnCompositionVideoLooped;
            _compositionVideoHost.Dispose();
            _compositionVideoHost = null;
        }
        _shaderDriver.Dispose();
        SyncContentScrollViewerCache();

        ClearStaticWallpaperImage();
        ResetCustomWallpaperHost();

        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }

        _currentLoadedWallpaperPath = null;
    }
}
