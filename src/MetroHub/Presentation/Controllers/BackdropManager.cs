using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Shaders;
using MetroHub.Presentation.Themes;

namespace MetroHub.Presentation.Controllers;

/// <summary>
/// Manages window backdrops (Mica, Acrylic, Windows Desktop Wallpaper, Custom Wallpapers, 
/// Bing Daily, Windows Spotlight Daily, video wallpapers, dimming, and parallax scrolling).
/// </summary>
public sealed class BackdropManager : IDisposable
{
    private static readonly SolidColorBrush AcrylicTintBrush = ThemeTokens.CreateFrozenBrush(Color.FromArgb(0x99, 0x0D, 0x0D, 0x11));
    private static readonly SolidColorBrush FallbackDarkBrush = ThemeTokens.CreateFrozenBrush(Color.FromArgb(0xEE, 0x10, 0x10, 0x14));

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

    // TEMPORARY scroll-overdraw diagnostic state. Remove once wallpaper scroll jank is fixed.
    private int _diagVariant;
    private Brush? _savedWindowBackground;
    private Visibility _savedHostVisibility = Visibility.Visible;

    /// <summary>
    /// TEMPORARY: whether the static wallpaper layer is baked into a GPU texture right now.
    /// Read by the [ScrollPacing] probe so each burst states which structure it measured.
    /// </summary>
    public static bool WallpaperLayerCached { get; private set; }

    public string? CurrentLoadedWallpaperPath => _currentLoadedWallpaperPath;
    public BackdropShaderDriver ShaderDriver => _shaderDriver;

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

        // TEMPORARY scroll-overdraw diagnostic hotkey. Remove together with ApplyDiagVariant.
        _window.PreviewKeyDown += OnDiagVariantKeyDown;
    }

    private bool _isBackdropConfigured;

    public void InvalidateBackdrop()
    {
        _isBackdropConfigured = false;
    }

    public void ApplyConfiguredBackdrop(bool force = true)
    {
        if (!force && _isBackdropConfigured) return;

        IntPtr hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;

        _window.Background = System.Windows.Media.Brushes.Transparent;
        var hs = HwndSource.FromHwnd(hwnd);
        if (hs?.CompositionTarget != null)
        {
            hs.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
        }

        var settings = _settingsProvider();
        bool isLiveShader = IsLiveShader(settings.BackdropType);
        bool isStaticWallpaper = IsStaticWallpaper(settings.BackdropType);

        if (isLiveShader)
        {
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
            _shaderDriver.Detach();
            CancelPendingWallpaperLoad();
            TeardownWallpaperVideo();

            if (_shaderHost != null)
            {
                _shaderHost.Effect = null;
                _shaderHost.Visibility = Visibility.Collapsed;
            }

            if (_customWallpaperHost != null)
            {
                _customWallpaperHost.Visibility = Visibility.Collapsed;
            }

            if (_wallpaperImage != null)
            {
                _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
                _wallpaperImage.Effect = null;
                ClearWallpaperLayerCache();
                _wallpaperImage.Source = null;
                _wallpaperImage.Visibility = Visibility.Collapsed;
            }

            _currentLoadedWallpaperPath = null;

            if (string.Equals(settings.BackdropType, "Acrylic", StringComparison.OrdinalIgnoreCase))
            {
                NativeMethods.ApplyMica(hwnd, dark: true, NativeMethods.DWMSBT_TRANSIENTWINDOW);
                if (_rootGrid != null)
                {
                    _rootGrid.Background = AcrylicTintBrush;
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

        _updateMenuChecksAction?.Invoke();
        _isBackdropConfigured = true;

        // TEMPORARY scroll-diagnostic marker. Remove together with the [ScrollPacing] probe.
        try
        {
            string imageInfo = _wallpaperImage?.Source is BitmapSource bmp
                ? $"{bmp.PixelWidth}x{bmp.PixelHeight}"
                : "none";
            int cacheScale = _wallpaperImage?.CacheMode is BitmapCache bc
                ? (int)Math.Round(bc.RenderAtScale * 100)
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
        // TEMPORARY: variant 2 bakes the whole wallpaper layer into one texture; moving a child
        // transform would invalidate that texture every frame, so parallax is frozen while active.
        if (_diagVariant == 2) return;

        if (_wallpaperTranslateTransform == null && _wallpaperVideoTranslateTransform == null) return;

        var settings = _settingsProvider();

        if (!SupportsParallax(settings.BackdropType) || !settings.WallpaperParallax || _contentScrollViewer == null)
        {
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
            return;
        }

        const double maxShift = 90.0;

        if (_contentScrollViewer.ScrollableHeight > 0)
        {
            double ratio = Math.Clamp(_contentScrollViewer.VerticalOffset / _contentScrollViewer.ScrollableHeight, 0.0, 1.0);
            double shift = -ratio * maxShift;
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = shift;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = shift;
        }
        else
        {
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0;
            if (_wallpaperVideoTranslateTransform != null) _wallpaperVideoTranslateTransform.Y = 0;
        }
    }

    public void SetWallpaperDim(double opacity)
    {
        var settings = _settingsProvider();
        settings.WallpaperDimOpacity = opacity;
        StorageService.SaveSettings(settings);
        ApplyConfiguredBackdrop();
    }

    public void TeardownWallpaperVideo()
    {
        if (_wallpaperVideo == null) return;
        try { _wallpaperVideo.BeginAnimation(UIElement.OpacityProperty, null); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Opacity"); }
        try { _wallpaperVideo.Stop(); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Stop"); }
        try { _wallpaperVideo.Source = null; } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Source"); }
        try { _wallpaperVideo.Close(); } catch (Exception ex) { Safe.Ignore(ex, "BackdropManager.TeardownVideo.Close"); }
        _wallpaperVideo.Visibility = Visibility.Collapsed;
    }

    public CancellationToken BeginNewWallpaperGeneration()
    {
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
        _shaderDriver.Detach();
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
        if (_wallpaperImage != null)
        {
            _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
            _wallpaperImage.Effect = null;
            ClearWallpaperLayerCache();
            _wallpaperImage.Source = null;
            _wallpaperImage.Visibility = Visibility.Collapsed;
        }
        _currentLoadedWallpaperPath = null;

        TeardownWallpaperVideo();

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
                _shaderDriver.Attach(active);
                return Task.CompletedTask;
            }

            _shaderHost.Effect = shader;
            _shaderDriver.Attach(shader);
        }
        else
        {
            _shaderDriver.Detach();
            _shaderHost.Effect = null;
        }

        return Task.CompletedTask;
    }

    public async Task UpdateWallpaperDisplayAsync(CancellationToken ct)
    {
        if (_customWallpaperHost == null || _wallpaperImage == null || _wallpaperScrim == null) return;

        _shaderDriver.Detach();

        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }

        int currentGen = _wallpaperLoadGeneration;
        var settings = _settingsProvider();
        string backdropType = settings.BackdropType;

        // Apply scrim dim opacity immediately with frozen Freezable brush
        ApplyScrim(settings.WallpaperDimOpacity);

        string? lastError = null;

        try
        {
            if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

            string? imagePath = null;

            if (string.Equals(backdropType, "DesktopWallpaper", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = GetActiveDesktopWallpaperPath();
            }
            else if (string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = settings.CustomWallpaperPath;
            }
            else if (string.Equals(backdropType, "BingDaily", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = await DailyWallpaperService.Instance.GetBingDailyWallpaperAsync(ct).ConfigureAwait(true);
            }
            else if (string.Equals(backdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = await DailyWallpaperService.Instance.GetSpotlightDailyWallpaperAsync(ct).ConfigureAwait(true);
            }

            // If user switched backdrop while awaiting, discard this stale result
            if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

            if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
            {
                if (DailyWallpaperService.IsVideoWallpaper(imagePath))
                {
                    _shaderDriver.Detach();
                    if (_wallpaperVideo == null) return;

                    // If already playing this exact video, ensure visibility and update parallax
                    if (string.Equals(_currentLoadedWallpaperPath, imagePath, StringComparison.OrdinalIgnoreCase) &&
                        _wallpaperVideo.Source != null && _wallpaperVideo.Visibility == Visibility.Visible)
                    {
                        _customWallpaperHost.Visibility = Visibility.Visible;
                        UpdateWallpaperParallax();
                        return;
                    }

                    // Release any static image memory
                    if (_wallpaperImage != null)
                    {
                        _wallpaperImage.Effect = null;
                        ClearWallpaperLayerCache();
                        _wallpaperImage.Source = null;
                        _wallpaperImage.Visibility = Visibility.Collapsed;
                    }

                    try
                    {
                        _currentLoadedWallpaperPath = imagePath;
                        var uri = new Uri(imagePath, UriKind.Absolute);
                        if (!Equals(_wallpaperVideo.Source, uri))
                        {
                            _wallpaperVideo.Source = uri;
                        }
                        _wallpaperVideo.Visibility = Visibility.Visible;
                        _customWallpaperHost.Visibility = Visibility.Visible;
                        UpdateWallpaperParallax();
                        _wallpaperVideo.Play();
                    }
                    catch (Exception ex)
                    {
                        Safe.Log(ex, "BackdropManager.LoadWallpaperVideo");
                        _currentLoadedWallpaperPath = null;
                        TeardownWallpaperVideo();
                        _toastAction(GetMissingCodecMessage(imagePath), true);
                    }
                    return;
                }

                // Static image wallpaper path: release any video decoder resources
                TeardownWallpaperVideo();

                ApplyScrim(settings.WallpaperDimOpacity);

                // If the exact same wallpaper is already active, reuse without reloading
                if (string.Equals(_currentLoadedWallpaperPath, imagePath, StringComparison.OrdinalIgnoreCase) &&
                    _wallpaperImage.Source != null)
                {
                    _wallpaperImage.Visibility = Visibility.Visible;
                    _customWallpaperHost.Visibility = Visibility.Visible;
                    AttachWallpaperLayerCache();
                    UpdateWallpaperParallax();
                    return;
                }

                _shaderDriver.Detach();
                _wallpaperImage.Effect = null;

                // Decode at exact 1:1 screen pixel width (up to 3840 max on 4K, downscale only)
                double screenW = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
                var (bmp, error) = await DailyWallpaperService.TryLoadWallpaperAsync(imagePath, screenW, ct).ConfigureAwait(true);
                lastError = error;

                if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

                if (bmp != null)
                {
                    _currentLoadedWallpaperPath = imagePath;
                    _wallpaperImage.Source = bmp;
                    _wallpaperImage.Visibility = Visibility.Visible;
                    _customWallpaperHost.Visibility = Visibility.Visible;
                    AttachWallpaperLayerCache();
                    UpdateWallpaperParallax();

                    // Subtle, silky smooth fade-in
                    var anim = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200));
                    _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, anim);
                    return;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "BackdropManager.UpdateWallpaperDisplayAsync");
            return;
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "BackdropManager.UpdateWallpaperDisplayAsync");
            lastError ??= ex.Message;
        }

        if (ct.IsCancellationRequested || currentGen != _wallpaperLoadGeneration) return;

        // Fallback to dark background if no image or video could be loaded
        _currentLoadedWallpaperPath = null;
        _shaderDriver.Detach();
        if (_wallpaperImage != null)
        {
            _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
            _wallpaperImage.Effect = null;
            ClearWallpaperLayerCache();
            _wallpaperImage.Source = null;
            _wallpaperImage.Visibility = Visibility.Collapsed;
        }
        TeardownWallpaperVideo();
        if (_customWallpaperHost != null)
        {
            _customWallpaperHost.Visibility = Visibility.Collapsed;
        }
        if (_rootGrid != null)
        {
            _rootGrid.Background = FallbackDarkBrush;
        }

        if (!string.IsNullOrEmpty(lastError) && string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase))
        {
            _toastAction(lastError, true);
        }
        UpdateWallpaperParallax();
    }

    public static bool IsStaticWallpaper(string? backdropType) =>
        string.Equals(backdropType, "Wallpaper", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "DesktopWallpaper", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "BingDaily", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backdropType, "SpotlightDaily", StringComparison.OrdinalIgnoreCase);

    public static bool IsLiveShader(string? backdropType) =>
        string.Equals(backdropType, "LiveShader", StringComparison.OrdinalIgnoreCase);

    public static bool IsWallpaperBackdrop(string? backdropType) =>
        IsStaticWallpaper(backdropType) || IsLiveShader(backdropType);

    public static bool SupportsDimming(string? backdropType) =>
        IsWallpaperBackdrop(backdropType);

    public static bool SupportsParallax(string? backdropType) =>
        IsStaticWallpaper(backdropType);

    private void ApplyScrim(double opacity)
    {
        if (_wallpaperScrim == null) return;

        if (opacity <= 0.01)
        {
            _wallpaperScrim.Background = System.Windows.Media.Brushes.Transparent;
            return;
        }

        double dim = Math.Clamp(opacity, 0.1, 0.9);
        byte alpha = (byte)(255 * dim);
        var scrimBrush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        scrimBrush.Freeze();
        _wallpaperScrim.Background = scrimBrush;
    }

    /// <summary>
    /// Bakes the static wallpaper layer into a single GPU texture. Without it WPF re-samples the
    /// full-window bitmap with Linear scaling and re-blends the scrim on every scroll frame, which
    /// is why image backdrops scrolled far worse than Mica/Acrylic (DWM composites those off-process).
    /// Parallax stays correct: a RenderTransform on a cached element moves the cached quad instead
    /// of re-rendering the layer.
    /// </summary>
    private void AttachWallpaperLayerCache()
    {
        if (_wallpaperImage?.Source is not BitmapSource source)
        {
            WallpaperLayerCached = false;
            return;
        }

        double scale = 1.0;
        try
        {
            double dpi = VisualTreeHelper.GetDpi(_wallpaperImage).DpiScaleX;
            double displayWidth = _window.ActualWidth > 0 ? _window.ActualWidth : SystemParameters.PrimaryScreenWidth;
            if (dpi > 1.0 && displayWidth > 1.0)
            {
                // Never cache above the source's own pixel density; avoid 4x textures for no gain.
                double sourceDensity = source.PixelWidth / displayWidth;
                if (sourceDensity > 1.0)
                {
                    scale = Math.Min(dpi, Math.Min(2.0, sourceDensity));
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "BackdropManager.WallpaperLayerCacheDpi");
            scale = 1.0;
        }

        if (scale < 1.0) scale = 1.0;

        if (_wallpaperImage.CacheMode is BitmapCache existing &&
            Math.Abs(existing.RenderAtScale - scale) <= 0.001)
        {
            WallpaperLayerCached = true;
            return;
        }

        _wallpaperImage.CacheMode = new BitmapCache
        {
            RenderAtScale = scale,
            SnapsToDevicePixels = false,
            EnableClearType = false
        };
        WallpaperLayerCached = true;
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

    public static string GetMissingCodecMessage(string path)
    {
        string ext = System.IO.Path.GetExtension(path);
        return ext.ToLowerInvariant() switch
        {
            ".webm" => "WebM codec missing. Install 'Web Media Extensions' from Microsoft Store or use .mp4.",
            ".mkv" => "MKV / HEVC codec missing. Install 'HEVC Video Extensions' from Microsoft Store.",
            ".mov" or ".qt" => "QuickTime codec missing. Convert to standard .mp4 (H.264).",
            ".avi" or ".divx" or ".xvid" => "AVI / DivX codec missing. Install K-Lite Codec Pack or use .mp4.",
            ".flv" or ".f4v" => "Flash Video codec missing. Convert to standard .mp4.",
            ".ts" or ".mts" or ".m2ts" or ".vob" or ".mpg" or ".mpeg" => "MPEG-2 codec missing. Install 'MPEG-2 Video Extension' from Microsoft Store.",
            ".ogv" or ".ogg" => "Ogg video codec missing. Install 'Web Media Extensions' from Microsoft Store.",
            ".wmv" or ".asf" => "Windows Media codec error. Enable Media Feature Pack in Windows Features.",
            _ => "Unsupported video codec. Try standard .mp4 (H.264) or install required codec."
        };
    }

    // ---------------------------------------------------------------------------------
    // TEMPORARY scroll-overdraw diagnostic. Remove once wallpaper scroll jank is fixed.
    // Ctrl+Shift+F10 cycles the wallpaper draw structure inside a single session so every
    // variant is measured on the same window, panel and cached content:
    //   0 baseline  : cached Image quad + full-window alpha scrim + cached content quad
    //   1 noScrim   : scrim forced fully transparent (isolates the full-window alpha blend)
    //   2 hostCache : image + scrim baked into ONE texture (isolates layer count)
    //   3 solidFill : no wallpaper layer at all (upper bound: cost of any WPF-drawn fill)
    // ---------------------------------------------------------------------------------
    private void OnDiagVariantKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        const System.Windows.Input.ModifierKeys required =
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift;

        if (e.Key != System.Windows.Input.Key.F10) return;
        if ((System.Windows.Input.Keyboard.Modifiers & required) != required) return;

        _diagVariant = (_diagVariant + 1) % 4;
        ApplyDiagVariant();
        e.Handled = true;
    }

    private void ApplyDiagVariant()
    {
        var settings = _settingsProvider();

        if (!IsStaticWallpaper(settings.BackdropType))
        {
            ScrollTrace.Write($"[WallpaperVariant] ignored type={settings.BackdropType} (not a wallpaper backdrop)");
            return;
        }

        if (_savedWindowBackground == null)
        {
            _savedWindowBackground = _window.Background;
            _savedHostVisibility = _customWallpaperHost?.Visibility ?? Visibility.Collapsed;
        }

        string name;
        switch (_diagVariant)
        {
            case 1:
                SetHostTextureCache(false);
                if (_wallpaperScrim != null) _wallpaperScrim.Background = Brushes.Transparent;
                if (_customWallpaperHost != null) _customWallpaperHost.Visibility = _savedHostVisibility;
                RestoreWindowBackground();
                name = "noScrim";
                break;

            case 2:
                SetHostTextureCache(true);
                if (settings.WallpaperDimOpacity > 0.01) ApplyScrim(settings.WallpaperDimOpacity);
                if (_customWallpaperHost != null) _customWallpaperHost.Visibility = _savedHostVisibility;
                RestoreWindowBackground();
                name = "hostCache";
                break;

            case 3:
                SetHostTextureCache(false);
                if (_customWallpaperHost != null) _customWallpaperHost.Visibility = Visibility.Collapsed;
                _window.Background = FallbackDarkBrush;
                name = "solidFill";
                break;

            default:
                SetHostTextureCache(false);
                if (_customWallpaperHost != null) _customWallpaperHost.Visibility = _savedHostVisibility;
                RestoreWindowBackground();
                ApplyScrim(settings.WallpaperDimOpacity);
                name = "baseline";
                break;
        }

        string marker = FormattableString.Invariant(
            $"[WallpaperVariant] variant={_diagVariant} name={name} wpCached={WallpaperLayerCached} hostCache={_customWallpaperHost?.CacheMode is not null} dim={settings.WallpaperDimOpacity:F2}");
        ScrollTrace.Write(marker);
        Serilog.Log.Information("{VariantLine}", marker);
    }

    private void RestoreWindowBackground()
    {
        if (_savedWindowBackground != null) _window.Background = _savedWindowBackground;
    }

    /// <summary>
    /// TEMPORARY: bakes the whole wallpaper layer (image + scrim) into a single GPU texture so the
    /// frame blits one quad instead of fill-blending two full-window layers.
    /// </summary>
    private void SetHostTextureCache(bool enabled)
    {
        if (_customWallpaperHost == null) return;

        if (enabled)
        {
            if (_wallpaperImage != null) ClearWallpaperLayerCache();
            if (_wallpaperTranslateTransform != null) _wallpaperTranslateTransform.Y = 0.0;
            if (_customWallpaperHost.CacheMode == null)
            {
                _customWallpaperHost.CacheMode = new BitmapCache
                {
                    RenderAtScale = 1.0,
                    SnapsToDevicePixels = false,
                    EnableClearType = false
                };
            }
            return;
        }

        _customWallpaperHost.CacheMode = null;
        AttachWallpaperLayerCache();
    }

    private void ClearWallpaperLayerCache()
    {
        if (_wallpaperImage != null) _wallpaperImage.CacheMode = null;
        WallpaperLayerCached = false;
    }

    public void Dispose()
    {
        // TEMPORARY scroll-overdraw diagnostic hotkey.
        _window.PreviewKeyDown -= OnDiagVariantKeyDown;

        CancelPendingWallpaperLoad();
        TeardownWallpaperVideo();
        _shaderDriver.Dispose();

        if (_wallpaperImage != null)
        {
            _wallpaperImage.BeginAnimation(UIElement.OpacityProperty, null);
            _wallpaperImage.Effect = null;
            ClearWallpaperLayerCache();
            _wallpaperImage.Source = null;
            _wallpaperImage.Visibility = Visibility.Collapsed;
        }

        if (_shaderHost != null)
        {
            _shaderHost.Effect = null;
            _shaderHost.Visibility = Visibility.Collapsed;
        }

        _currentLoadedWallpaperPath = null;
    }
}
