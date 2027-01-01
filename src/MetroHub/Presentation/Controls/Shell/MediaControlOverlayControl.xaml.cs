using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using MetroHub.Core.Media;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Media;

namespace MetroHub.Presentation.Controls;

/// <summary>
/// Pure media transport bar content hosted inside <see cref="MediaControlOverlayWindow"/>.
/// </summary>
public sealed partial class MediaControlOverlayControl : UserControl, IDisposable
{
    private const long QualityMenuReopenGuardMs = 250;

    private enum LiveAnimationMode
    {
        None,
        Broadcast,
        Buffering
    }

    private OnlineMediaEngine? _mediaEngine;
    private Func<AppSettings>? _settingsProvider;
    private Action? _openDialogAction;

    private bool _isActive;
    private bool _isLiveBadgeVisible;
    private bool _isLiveBuffering;
    private bool _isLiveBehind;
    private LiveAnimationMode _liveAnimationMode;
    private bool _isHeartbeatSubscribed;
    private bool _isSeeking;
    private bool _isAdjustingVolume;
    private bool _isQualityMenuOpen;
    private bool _isHistoryMenuOpen;
    private bool _isInfoFlyoutOpen;
    private bool _suppressClosedTimestamp;
    private bool _closedEventObserved;
    private bool _ignoreNextClosedNotification;
    private long _lastMenuClosedTickMs;
    private object? _lastClosedMenu;
    private bool _isSyncingUi;
    private bool _isDisposed;
    private Storyboard? _liveWaveStoryboard;
    private IReadOnlyList<ResolvedVideoQuality> _renderedQualities = [];
    private int _renderedActiveQualityHeight;
    private readonly Dictionary<string, Task<BitmapImage?>> _faviconTasks = new(StringComparer.OrdinalIgnoreCase);

    public event Action? InteractionCompleted;

    public bool IsInteracting =>
        _isSeeking ||
        _isAdjustingVolume ||
        _isQualityMenuOpen ||
        QualityMenu.IsOpen ||
        _isHistoryMenuOpen ||
        HistoryMenu.IsOpen ||
        _isInfoFlyoutOpen ||
        InfoFlyout.IsOpen;

    public MediaControlOverlayControl()
    {
        InitializeComponent();
        QualityMenu.PlacementTarget = QualityButton;
        HistoryMenu.PlacementTarget = HistoryButton;
    }

    public void Attach(
        OnlineMediaEngine mediaEngine,
        Func<AppSettings> settingsProvider,
        Action openDialogAction)
    {
        ArgumentNullException.ThrowIfNull(mediaEngine);
        ArgumentNullException.ThrowIfNull(settingsProvider);
        ArgumentNullException.ThrowIfNull(openDialogAction);

        Detach();
        _isDisposed = false;
        _mediaEngine = mediaEngine;
        _settingsProvider = settingsProvider;
        _openDialogAction = openDialogAction;
        _mediaEngine.StateChanged += OnBackdropVideoStateChanged;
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
            CloseMenus();
            SyncHeartbeatSubscription(false);
        }

        SyncLiveWaveAnimation();
    }

    public void CloseMenus()
    {
        bool closedQualityAsync = ClosePopup(() => QualityMenu.IsOpen, v => QualityMenu.IsOpen = v, ref _isQualityMenuOpen);
        bool closedHistoryAsync = ClosePopup(() => HistoryMenu.IsOpen, v => HistoryMenu.IsOpen = v, ref _isHistoryMenuOpen);
        bool closedInfoAsync = ClosePopup(() => InfoFlyout.IsOpen, v => InfoFlyout.IsOpen = v, ref _isInfoFlyoutOpen);
        _lastMenuClosedTickMs = 0;
        _lastClosedMenu = null;
        NotifyAsyncPopupClosed(closedQualityAsync || closedHistoryAsync || closedInfoAsync);
    }

    private void CloseQualityMenu() =>
        NotifyAsyncPopupClosed(ClosePopup(() => QualityMenu.IsOpen, v => QualityMenu.IsOpen = v, ref _isQualityMenuOpen));

    private void NotifyAsyncPopupClosed(bool closedAsync)
    {
        if (!closedAsync) return;

        // Popup/ContextMenu Closed may arrive asynchronously after IsOpen = false; ignore that stale notification.
        _ignoreNextClosedNotification = true;
        if (_isActive)
        {
            InteractionCompleted?.Invoke();
        }
    }

    private bool ClosePopup(Func<bool> getOpen, Action<bool> setOpen, ref bool isOpen)
    {
        bool wasOpen = isOpen || getOpen();
        isOpen = false;
        bool closedEventFired = false;

        if (getOpen())
        {
            _suppressClosedTimestamp = true;
            _closedEventObserved = false;
            try
            {
                setOpen(false);
                closedEventFired = _closedEventObserved;
            }
            finally
            {
                _suppressClosedTimestamp = false;
            }
        }

        return wasOpen && !closedEventFired;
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

    internal static string FormatQualityLabel(int height) =>
        BackdropCatalog.FormatOnlineVideoQualityLabel(height);

    private void Detach()
    {
        SetActive(false);
        ClearQualityMenu();
        ClearMenuItems(HistoryMenu, OnHistoryOptionClick);
        _faviconTasks.Clear();

        if (_mediaEngine != null)
        {
            _mediaEngine.StateChanged -= OnBackdropVideoStateChanged;
            _mediaEngine = null;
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
        if (_isDisposed || _mediaEngine == null) return;
        ApplyPlaybackState(_mediaEngine.GetPlaybackState());
    }

    internal void ApplyPlaybackState(OnlineVideoPlaybackState state)
    {
        if (_isDisposed) return;

        _isSyncingUi = true;
        try
        {
            PrevButton.IsEnabled = state.CanGoPrevious;
            NextButton.IsEnabled = state.CanGoNext;
            PlayPauseButton.IsEnabled = state.IsActive || state.IsDeferredStartup;

            PlayPauseIcon.Text = state.IsPaused ? "\uE768" : "\uE769";
            AutomationProperties.SetName(PlayPauseButton, state.IsPaused ? "Play Video" : "Pause Video");

            bool showLive = state.IsLive || (state.IsActive && !state.CanSeek);
            bool isBuffering = showLive && state.IsBuffering;
            bool isBehind = showLive && (state.IsBehindLive || state.IsPaused);
            _isLiveBadgeVisible = showLive;
            _isLiveBuffering = isBuffering;
            _isLiveBehind = isBehind;
            SeekbarPanel.Visibility = showLive ? Visibility.Collapsed : Visibility.Visible;
            LiveBadge.Visibility = showLive ? Visibility.Visible : Visibility.Collapsed;
            if (showLive)
            {
                LiveBadge.SetResourceReference(
                    BackgroundProperty,
                    isBehind ? "SurfaceGlassBrush" : "StatusDangerPressedBrush");
                string liveLabel = isBuffering ? "Buffering Live" : (isBehind ? "Jump to Live" : "Reload Live");
                LiveBadge.ToolTip = liveLabel;
                AutomationProperties.SetName(LiveBadge, liveLabel);

                LiveBufferSpinner.Visibility = isBuffering ? Visibility.Visible : Visibility.Collapsed;
                LiveDot.Visibility = isBuffering ? Visibility.Collapsed : Visibility.Visible;
                Visibility waveVis = isBuffering || isBehind ? Visibility.Collapsed : Visibility.Visible;
                LiveWave1.Visibility = waveVis;
                LiveWave2.Visibility = waveVis;
            }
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

            SyncQualityControls(state.IsActive, state.AvailableQualities, state.ActiveQualityHeight);
            ShuffleButton.IsEnabled = state.CanGoNext;
            string shuffleLabel = state.IsShuffleEnabled ? "Shuffle: On" : "Shuffle: Off";
            ShuffleButton.ToolTip = shuffleLabel;
            AutomationProperties.SetName(ShuffleButton, shuffleLabel);
            if (state.IsShuffleEnabled && state.CanGoNext)
            {
                ShuffleIcon.SetResourceReference(TextBlock.ForegroundProperty, "SystemAccentColorPrimaryBrush");
            }
            else
            {
                ShuffleIcon.ClearValue(TextBlock.ForegroundProperty);
            }
            HistoryButton.IsEnabled = IsControlEnabled() &&
                                      _settingsProvider?.Invoke().OnlineVideoHistory is { Count: > 0 };
            InfoButton.IsEnabled = IsControlEnabled() && state.IsActive;
            if (InfoFlyout.IsOpen)
            {
                RefreshInfoFlyout();
            }
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    private void OnLiveBadgeClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.JumpToLive();
        }
    }

    private void OnShuffleClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.ToggleShuffle();
        }
    }

    private void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.StepHistory(-1);
        }
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.TogglePlayPause();
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.StepHistory(1);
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
        _mediaEngine?.Seek(TimeSpan.FromSeconds(Math.Max(0.0, seconds)));
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (IsControlEnabled())
        {
            _mediaEngine?.ToggleMute();
        }
    }

    private void OnVolumeDragStarted(object? sender, EventArgs e) => _isAdjustingVolume = true;

    private void OnVolumeDragCompleted(object? sender, EventArgs e)
    {
        _isAdjustingVolume = false;
        if (IsControlEnabled())
        {
            _mediaEngine?.SetVolume(VolumeSlider.Value / 100.0, persist: true);
        }
        InteractionCompleted?.Invoke();
    }

    private void OnVolumeValueChanged(object? sender, double newValue)
    {
        if (_isSyncingUi || !IsControlEnabled()) return;
        _mediaEngine?.SetVolume(newValue / 100.0, persist: !_isAdjustingVolume);
    }

    private void OnOpenDialogClick(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (IsControlEnabled())
        {
            _openDialogAction?.Invoke();
        }
    }

    private void OnQualityButtonPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!QualityMenu.IsOpen) return;
        e.Handled = true;
        CloseMenus();
    }

    private void OnQualityButtonClick(object sender, RoutedEventArgs e)
    {
        if (QualityMenu.IsOpen)
        {
            CloseMenus();
            return;
        }

        if (ShouldSuppressMenuReopen(QualityMenu)) return;

        OpenTopMenu(QualityMenu, QualityButton, ref _isQualityMenuOpen);
    }

    private void OnHistoryButtonPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HistoryMenu.IsOpen) return;
        e.Handled = true;
        CloseMenus();
    }

    private void OnHistoryButtonClick(object sender, RoutedEventArgs e)
    {
        if (HistoryMenu.IsOpen)
        {
            CloseMenus();
            return;
        }

        if (ShouldSuppressMenuReopen(HistoryMenu)) return;

        RebuildHistoryMenu();
        OpenTopMenu(HistoryMenu, HistoryButton, ref _isHistoryMenuOpen);
    }

    private void OnInfoButtonPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!InfoFlyout.IsOpen) return;
        e.Handled = true;
        CloseMenus();
    }

    private void OnInfoButtonClick(object sender, RoutedEventArgs e)
    {
        if (InfoFlyout.IsOpen)
        {
            CloseMenus();
            return;
        }

        if (ShouldSuppressMenuReopen(InfoFlyout) || !IsControlEnabled()) return;

        CloseMenus();
        RefreshInfoFlyout();
        _isInfoFlyoutOpen = true;
        InfoFlyout.Show();
    }

    private void RefreshInfoFlyout()
    {
        if (_mediaEngine == null) return;
        bool isAudioOnly = _mediaEngine.GetPlaybackState().IsAudioOnly;
        Visibility videoRowVisibility = isAudioOnly ? Visibility.Collapsed : Visibility.Visible;
        InfoResolutionLabel.Visibility = videoRowVisibility;
        InfoResolutionText.Visibility = videoRowVisibility;
        InfoRangeLabel.Visibility = videoRowVisibility;
        InfoRangeText.Visibility = videoRowVisibility;

        OnlineVideoInfo info = _mediaEngine.GetVideoInfo();
        InfoResolutionText.Text = info.Resolution;
        InfoCodecsText.Text = info.Codecs;
        InfoBitrateText.Text = info.Bitrate;
        InfoBufferText.Text = info.Buffer;
        InfoRangeText.Text = info.Range;
        InfoSizeText.Text = info.Size;
    }

    private bool ShouldSuppressMenuReopen(object menu)
    {
        // ContextMenu closes on outside mouse-down before Click fires; suppress instant reopen flicker.
        if (ReferenceEquals(_lastClosedMenu, menu) &&
            _lastMenuClosedTickMs > 0 &&
            Environment.TickCount64 - _lastMenuClosedTickMs < QualityMenuReopenGuardMs)
        {
            _lastMenuClosedTickMs = 0;
            _lastClosedMenu = null;
            return true;
        }

        return false;
    }

    private void OpenTopMenu(ContextMenu menu, Button target, ref bool isOpen)
    {
        if (menu.Items.Count == 0) return;

        CloseMenus();
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Top;
        isOpen = true;
        menu.IsOpen = true;
    }

    private void OnQualityMenuOpened(object? sender, RoutedEventArgs e) => OnMenuOpened(ref _isQualityMenuOpen);

    private void OnQualityMenuClosed(object? sender, RoutedEventArgs e) => OnMenuClosed(QualityMenu, ref _isQualityMenuOpen);

    private void OnHistoryMenuOpened(object? sender, RoutedEventArgs e) => OnMenuOpened(ref _isHistoryMenuOpen);

    private void OnHistoryMenuClosed(object? sender, RoutedEventArgs e) => OnMenuClosed(HistoryMenu, ref _isHistoryMenuOpen);

    private void OnInfoFlyoutOpened(Wpf.Ui.Controls.Flyout sender, RoutedEventArgs e) => OnMenuOpened(ref _isInfoFlyoutOpen);

    private void OnInfoFlyoutClosed(Wpf.Ui.Controls.Flyout sender, RoutedEventArgs e) => OnMenuClosed(InfoFlyout, ref _isInfoFlyoutOpen);

    private void OnMenuOpened(ref bool isOpen)
    {
        isOpen = true;
        _ignoreNextClosedNotification = false;
    }

    private void OnMenuClosed(object menu, ref bool isOpen)
    {
        isOpen = false;
        _closedEventObserved = true;
        if (_ignoreNextClosedNotification)
        {
            _ignoreNextClosedNotification = false;
            return;
        }

        if (!_suppressClosedTimestamp)
        {
            _lastMenuClosedTickMs = Environment.TickCount64;
            _lastClosedMenu = menu;
        }

        if (_isActive)
        {
            InteractionCompleted?.Invoke();
        }
    }

    private void OnQualityOptionClick(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (sender is MenuItem { Tag: int height } && IsControlEnabled())
        {
            _mediaEngine?.SelectQuality(height);
        }
    }

    private void OnHistoryOptionClick(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (sender is MenuItem { Tag: string url } && IsControlEnabled())
        {
            _mediaEngine?.SelectVideo(url);
        }
    }

    internal static string? ResolveFaviconRootUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;
        if (OnlineVideoResolver.IsSoundCloudSource(null, uri.Host))
            return "https://soundcloud.com/";
        if (OnlineVideoResolver.IsBandcampSource(null, uri.Host))
            return "https://bandcamp.com/";
        if (OnlineVideoResolver.IsYouTubeMusicSource(uri.Host))
            return "https://music.youtube.com/";
        if (string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase))
            return "https://www.youtube.com/";
        return uri.GetLeftPart(UriPartial.Authority) + "/";
    }

    private void RebuildHistoryMenu()
    {
        ClearMenuItems(HistoryMenu, OnHistoryOptionClick);
        AppSettings? settings = _settingsProvider?.Invoke();
        List<OnlineVideoHistoryItem>? history = settings?.OnlineVideoHistory;
        if (history is not { Count: > 0 }) return;

        string? activeUrl = settings?.OnlineVideoUrl?.Trim();
        for (int i = 0; i < history.Count; i++)
        {
            OnlineVideoHistoryItem entry = history[i];
            if (string.IsNullOrWhiteSpace(entry.Url)) continue;

            string url = entry.Url.Trim();
            string rawTitle = string.IsNullOrWhiteSpace(entry.Title) ? url : entry.Title;
            string title = OnlineVideoResolver.SanitizeTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(title)) title = url;
            bool isSelected = !string.IsNullOrEmpty(activeUrl) &&
                              string.Equals(url, activeUrl, StringComparison.OrdinalIgnoreCase);

            var item = new MenuItem
            {
                Icon = CreateHistorySourceIcon(url),
                Header = new TextBlock
                {
                    Text = title,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Tag = url,
                ToolTip = title,
                IsChecked = isSelected
            };
            AutomationProperties.SetName(item, title);
            item.Click += OnHistoryOptionClick;
            HistoryMenu.Items.Add(item);
        }
    }

    private Image? CreateHistorySourceIcon(string url)
    {
        if (ResolveFaviconRootUrl(url) is not string rootUrl) return null;

        var icon = new Image { Width = 16, Height = 16, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);

        if (!_faviconTasks.TryGetValue(rootUrl, out Task<BitmapImage?>? task))
            _faviconTasks[rootUrl] = task = LoadHistoryFaviconAsync(rootUrl);

        if (task.IsCompletedSuccessfully) icon.Source = task.Result;
        else _ = AssignIconWhenReadyAsync(icon, task);
        return icon;
    }

    private async Task AssignIconWhenReadyAsync(Image icon, Task<BitmapImage?> task)
    {
        BitmapImage? bmp = await task;
        if (!_isDisposed && bmp is not null) icon.Source = bmp;
    }

    private static Task<BitmapImage?> LoadHistoryFaviconAsync(string rootUrl) => Task.Run(async () =>
    {
        try
        {
            string? path = WebFaviconService.GetCachedIconPath(rootUrl);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                path = (await WebFaviconService.GetFaviconPathAsync(rootUrl).ConfigureAwait(false)).IconPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = fs;
            bmp.DecodePixelWidth = 32;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) { Safe.Ignore(ex, "MediaControlOverlayControl.LoadHistoryFavicon"); return null; }
    });

    private void SyncQualityControls(
        bool isVideoActive,
        IReadOnlyList<ResolvedVideoQuality>? qualities,
        int activeHeight)
    {
        if (!isVideoActive || qualities is not { Count: > 1 })
        {
            QualityButton.Visibility = Visibility.Collapsed;
            QualityButtonText.Text = string.Empty;
            CloseQualityMenu();
            ClearQualityMenu();
            return;
        }

        string activeLabel = FormatQualityLabel(activeHeight);
        QualityButtonText.Text = activeLabel;
        AutomationProperties.SetName(QualityButton, $"Video Quality: {activeLabel}");
        QualityButton.Visibility = Visibility.Visible;

        if (!AreQualitiesEqual(_renderedQualities, qualities) || _renderedActiveQualityHeight != activeHeight)
        {
            RebuildQualityMenu(qualities, activeHeight);
        }
    }

    private void RebuildQualityMenu(IReadOnlyList<ResolvedVideoQuality> qualities, int activeHeight)
    {
        ClearQualityMenu();

        for (int i = 0; i < qualities.Count; i++)
        {
            ResolvedVideoQuality quality = qualities[i];
            bool isSelected = activeHeight > 0 && quality.Height == activeHeight;
            string label = string.IsNullOrWhiteSpace(quality.Label)
                ? FormatQualityLabel(quality.Height)
                : quality.Label;

            var item = new MenuItem
            {
                Header = label,
                Tag = quality.Height,
                IsChecked = isSelected
            };
            AutomationProperties.SetName(item, label);
            item.Click += OnQualityOptionClick;
            QualityMenu.Items.Add(item);
        }

        _renderedQualities = qualities;
        _renderedActiveQualityHeight = activeHeight;
    }

    private void ClearQualityMenu()
    {
        ClearMenuItems(QualityMenu, OnQualityOptionClick);
        _renderedQualities = [];
        _renderedActiveQualityHeight = 0;
    }

    private static void ClearMenuItems(ContextMenu menu, RoutedEventHandler clickHandler)
    {
        foreach (object child in menu.Items)
        {
            if (child is MenuItem item)
            {
                item.Click -= clickHandler;
            }
        }
        menu.Items.Clear();
    }

    private static bool AreQualitiesEqual(
        IReadOnlyList<ResolvedVideoQuality> current,
        IReadOnlyList<ResolvedVideoQuality> next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current.Count != next.Count) return false;

        for (int i = 0; i < current.Count; i++)
        {
            if (current[i].Height != next[i].Height ||
                !string.Equals(current[i].Label, next[i].Label, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void SyncLiveWaveAnimation()
    {
        LiveAnimationMode desired = (!_isActive || !_isLiveBadgeVisible || _isDisposed)
            ? LiveAnimationMode.None
            : (_isLiveBuffering
                ? LiveAnimationMode.Buffering
                : (_isLiveBehind ? LiveAnimationMode.None : LiveAnimationMode.Broadcast));

        if (desired == _liveAnimationMode) return;

        if (_liveWaveStoryboard != null)
        {
            _liveWaveStoryboard.Stop(this);
            _liveWaveStoryboard.Remove(this);
            _liveWaveStoryboard = null;
        }

        _liveAnimationMode = desired;
        if (desired == LiveAnimationMode.None) return;

        _liveWaveStoryboard = desired == LiveAnimationMode.Buffering
            ? BuildLiveBufferStoryboard()
            : BuildLiveWaveStoryboard();
        _liveWaveStoryboard.Begin(this, isControllable: true);
    }

    private Storyboard BuildLiveBufferStoryboard()
    {
        var storyboard = new Storyboard();
        int refreshRate = NativeMethods.GetScreenRefreshRate();
        Timeline.SetDesiredFrameRate(storyboard, refreshRate > 0 ? refreshRate : 60);

        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(spin, LiveBufferSpinner);
        Storyboard.SetTargetProperty(spin, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
        storyboard.Children.Add(spin);
        return storyboard;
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
