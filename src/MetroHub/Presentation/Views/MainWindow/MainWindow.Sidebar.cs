using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;

namespace MetroHub;

public sealed partial class MainWindow
{
    private DispatcherTimer? _sidebarIntentTimer;
    private DispatcherTimer? _sidebarGraceTimer;
    private RectangleGeometry? _canvasScissorGeom;
    private TranslateTransform? _canvasScissorTranslate;
    private TranslateTransform? SidebarRailTranslate => SidebarRail?.RenderTransform as TranslateTransform;
    private int _sidebarAnimVersion;
    private double _sidebarTargetX = -52;
    private BitmapCache? _sidebarBitmapCache;

    private void EnableSidebarAnimationCache()
    {
        if (SidebarRail == null) return;

        _sidebarBitmapCache ??= new BitmapCache
        {
            RenderAtScale = 1.0,
            EnableClearType = false,
            SnapsToDevicePixels = false
        };

        _sidebarBitmapCache.SnapsToDevicePixels = false;
        SidebarRail.SnapsToDevicePixels = false;

        if (SidebarRail.CacheMode != _sidebarBitmapCache)
        {
            SidebarRail.CacheMode = _sidebarBitmapCache;
        }
    }

    private void DisableSidebarAnimationCache(int capturedVersion)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (capturedVersion == _sidebarAnimVersion && SidebarRail != null)
            {
                SidebarRail.CacheMode = null;
                SidebarRail.SnapsToDevicePixels = true;
                if (_sidebarBitmapCache != null)
                {
                    _sidebarBitmapCache.SnapsToDevicePixels = true;
                }
            }
        }, DispatcherPriority.Background).FireAndForget("MainWindow.Sidebar.DisableAnimationCache");
    }

    private void SetupSidebarTimers()
    {
        _sidebarIntentTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _sidebarIntentTimer.Tick += OnSidebarIntentTimerTick;

        _sidebarGraceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _sidebarGraceTimer.Tick += OnSidebarGraceTimerTick;

        SettingsService.Instance.SettingChanged += prop =>
        {
            if (prop is nameof(AppSettings.SidebarPinned) or nameof(AppSettings.SidebarAutoHide))
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (Settings.SidebarPinned)
                    {
                        ShowSidebarRail();
                    }
                    else if (AllAppsDrawer == null || !AllAppsDrawer.IsOpen)
                    {
                        Point mousePos = Mouse.GetPosition(this);
                        bool isMouseOverRail = (SidebarRail != null && SidebarRail.IsMouseOver) || (mousePos.X >= 0 && mousePos.X <= 48);
                        if (!isMouseOverRail)
                        {
                            HideSidebarRail(immediate: false, force: true);
                        }
                    }
                }).FireAndForget("MainWindow.Sidebar.OnSettingChanged");
            }
        };
    }

    private void UpdateSidebarVisibilityInitial()
    {
        if (SidebarRailTranslate == null || SidebarRail == null) return;
        if (Settings.SidebarPinned)
        {
            _sidebarTargetX = 0;
            SidebarRailTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarRailTranslate.X = 0;
        }
        else
        {
            _sidebarTargetX = -52;
            SidebarRailTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarRailTranslate.X = -52;
        }
    }

    private void OnSidebarShortcutsChanged(object? sender, EventArgs e)
    {
        StorageService.SaveSettings(Settings);
    }

    private void OnLeftEdgeHoverStripMouseEnter(object sender, MouseEventArgs e)
    {
        if (Settings.SidebarPinned) return;
        _sidebarGraceTimer?.Stop();
        _sidebarIntentTimer?.Stop();
        _sidebarIntentTimer?.Start();
    }

    private void OnLeftEdgeHoverStripMouseLeave(object sender, MouseEventArgs e)
    {
        if (SidebarRailTranslate != null && SidebarRailTranslate.X <= -50)
        {
            _sidebarIntentTimer?.Stop();
        }
    }

    private void OnLeftEdgeHoverStripDragEnter(object sender, DragEventArgs e)
    {
        ShowSidebarRail();
    }

    private void OnSidebarIntentTimerTick(object? sender, EventArgs e)
    {
        _sidebarIntentTimer?.Stop();
        if ((LeftEdgeHoverStrip != null && LeftEdgeHoverStrip.IsMouseOver) ||
            (SidebarRail != null && SidebarRail.IsMouseOver))
        {
            ShowSidebarRail();
        }
        else
        {
            Point mousePos = Mouse.GetPosition(this);
            if (mousePos.X <= 48 && mousePos.X >= 0)
            {
                ShowSidebarRail();
            }
        }
    }

    private void OnSidebarRailMouseEnter(object sender, MouseEventArgs e)
    {
        _sidebarGraceTimer?.Stop();
        _sidebarIntentTimer?.Stop();
        if (SidebarRailTranslate != null && _sidebarTargetX != 0)
        {
            ShowSidebarRail();
        }
    }

    private void OnSidebarRailMouseLeave(object sender, MouseEventArgs e)
    {
        if (Settings.SidebarPinned) return;
        if (AllAppsDrawer != null && AllAppsDrawer.IsOpen) return;
        if (IsDialogOpen) return;

        _sidebarGraceTimer?.Stop();
        _sidebarGraceTimer?.Start();
    }

    private void OnSidebarGraceTimerTick(object? sender, EventArgs e)
    {
        _sidebarGraceTimer?.Stop();

        if (Settings.SidebarPinned) return;
        if (AllAppsDrawer != null && AllAppsDrawer.IsOpen) return;
        if (IsDialogOpen) return;

        if (SidebarRail != null && SidebarRail.IsMouseOver) return;
        if (LeftEdgeHoverStrip != null && LeftEdgeHoverStrip.IsMouseOver) return;

        Point mousePos = Mouse.GetPosition(this);
        if (mousePos.X <= 48 && mousePos.X >= 0) return;

        HideSidebarRail();
    }

    public void ShowSidebarRail()
    {
        _sidebarGraceTimer?.Stop();
        if (_sidebarTargetX == 0 && SidebarRailTranslate != null && SidebarRailTranslate.HasAnimatedProperties)
        {
            return;
        }

        _sidebarTargetX = 0;
        if (SidebarRailTranslate == null || SidebarRail == null) return;

        if (Math.Abs(SidebarRailTranslate.X) < 0.1 && !SidebarRailTranslate.HasAnimatedProperties)
        {
            SidebarRail.CacheMode = null;
            SidebarRail.SnapsToDevicePixels = true;
            if (_sidebarBitmapCache != null)
            {
                _sidebarBitmapCache.SnapsToDevicePixels = true;
            }
            return;
        }

        EnableSidebarAnimationCache();
        int capturedVersion = ++_sidebarAnimVersion;

        double startX = SidebarRailTranslate.X;
        SidebarRailTranslate.X = 0;

        var anim = new DoubleAnimation
        {
            From = startX,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (s, e) => DisableSidebarAnimationCache(capturedVersion);

        SidebarRailTranslate.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    public void HideSidebarRail(bool immediate = false, bool force = false)
    {
        if (Settings.SidebarPinned) return;
        if (AllAppsDrawer != null && AllAppsDrawer.IsOpen) return;
        if (IsDialogOpen && !force) return;
        if (SidebarRail == null || SidebarRailTranslate == null) return;

        _sidebarTargetX = -52;

        if (immediate)
        {
            _sidebarIntentTimer?.Stop();
            _sidebarGraceTimer?.Stop();
            _sidebarAnimVersion++;
            SidebarRail.CacheMode = null;
            SidebarRail.SnapsToDevicePixels = true;
            if (_sidebarBitmapCache != null)
            {
                _sidebarBitmapCache.SnapsToDevicePixels = true;
            }
            SidebarRailTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarRailTranslate.X = -52;
            return;
        }

        if (SidebarRailTranslate.X <= -52 && !SidebarRailTranslate.HasAnimatedProperties)
        {
            SidebarRail.CacheMode = null;
            SidebarRail.SnapsToDevicePixels = true;
            if (_sidebarBitmapCache != null)
            {
                _sidebarBitmapCache.SnapsToDevicePixels = true;
            }
            return;
        }

        EnableSidebarAnimationCache();
        int capturedVersion = ++_sidebarAnimVersion;

        double startX = SidebarRailTranslate.X;
        SidebarRailTranslate.X = -52;

        var anim = new DoubleAnimation
        {
            From = startX,
            To = -52,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (s, e) => DisableSidebarAnimationCache(capturedVersion);

        SidebarRailTranslate.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private MetroHub.Presentation.Views.Settings.SettingsWindow? _settingsWindow;

    private void OnSidebarSettingsRequested(object? sender, EventArgs e)
    {
        OpenSettingsWindow();
    }

    public void OpenSettingsWindow(string? initialCategoryId = null)
    {
        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            if (!string.IsNullOrWhiteSpace(initialCategoryId) &&
                _settingsWindow.DataContext is MetroHub.Presentation.Views.Settings.SettingsShellViewModel existingShell)
            {
                existingShell.NavigateToCategoryById(initialCategoryId);
            }
            _settingsWindow.Activate();
            return;
        }

        try
        {
            _settingsWindow = new MetroHub.Presentation.Views.Settings.SettingsWindow
            {
                Owner = this
            };
            if (!string.IsNullOrWhiteSpace(initialCategoryId) &&
                _settingsWindow.DataContext is MetroHub.Presentation.Views.Settings.SettingsShellViewModel shell)
            {
                shell.NavigateToCategoryById(initialCategoryId);
            }
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.ShowDialog();
        }
        finally
        {
            _settingsWindow = null;
        }
    }

    private void OnSidebarAppsToggleRequested(object? sender, EventArgs e)
    {
        AllAppsDrawer?.Toggle();
    }

    private void OnSidebarAppsOpenRequested(object? sender, EventArgs e)
    {
        if (IsDialogOpen) return;
        if (AllAppsDrawer != null && !AllAppsDrawer.IsOpen)
        {
            AllAppsDrawer.Open();
        }
    }

    private void OnDrawerOpened(object? sender, EventArgs e)
    {
        ShowSidebarRail();
        SidebarRail?.SetAppsDrawerActive(true);
        ApplyCanvasDrawerClip(true);
    }

    private void OnDrawerClosing(object? sender, EventArgs e)
    {
        SidebarRail?.SetAppsDrawerActive(false);
        ApplyCanvasDrawerClip(false);
    }

    private void OnDrawerClosed(object? sender, EventArgs e)
    {
        SidebarRail?.SetAppsDrawerActive(false);
        ApplyCanvasDrawerClip(false);
        if (!Settings.SidebarPinned)
        {
            if (SidebarRail != null && !SidebarRail.IsMouseOver)
            {
                _sidebarGraceTimer?.Start();
            }
        }
    }

    private void ApplyCanvasDrawerClip(bool isDrawerOpen)
    {
        if (MainContentAreaGrid == null) return;

        if (!isDrawerOpen)
        {
            MainContentAreaGrid.Clip = null;
            if (ContentScrollViewer != null) ContentScrollViewer.Clip = null;
            if (_canvasScissorTranslate != null)
            {
                _canvasScissorTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                _canvasScissorTranslate.X = 0;
            }
            return;
        }

        double drawerWidth = AllAppsDrawer?.DrawerWidth ?? 340.0;
        if (drawerWidth <= 0) drawerWidth = 340.0;

        _canvasScissorTranslate ??= new TranslateTransform(0, 0);
        _canvasScissorTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        _canvasScissorTranslate.X = drawerWidth;

        _canvasScissorGeom ??= new RectangleGeometry
        {
            Transform = _canvasScissorTranslate
        };

        double clipWidth = Math.Max(5000, (ActualWidth > 0 ? ActualWidth : 1920) + 1000);
        double clipHeight = Math.Max(5000, (ActualHeight > 0 ? ActualHeight : 1080) + 1000);
        _canvasScissorGeom.Rect = new Rect(0, 0, clipWidth, clipHeight);

        MainContentAreaGrid.Clip = _canvasScissorGeom;
    }

    private void OnDrawerAppPinRequested(object? sender, CatalogItemModel item)
    {
        PinCatalogItem(item, null);
    }

    private void OnDrawerFilePinRequested(object? sender, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            AddFileAsTile(filePath, 0, 0, recordHistory: true);
        }
    }

    private void OnDrawerFileUnpinRequested(object? sender, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string norm = SidebarPinningService.NormalizeTarget(filePath);
        var matched = Tiles.Where(tile =>
            !string.IsNullOrEmpty(tile.TargetPath) &&
            string.Equals(SidebarPinningService.NormalizeTarget(tile.TargetPath), norm, StringComparison.OrdinalIgnoreCase)
        ).ToList();

        if (matched.Count > 0)
        {
            BatchUnpinTiles(matched);
        }
    }

    private void OnDrawerAppUnpinRequested(object? sender, CatalogItemModel item)
    {
        if (item == null) return;
        var matched = Tiles.Where(tile =>
            (!string.IsNullOrEmpty(item.TargetPath) && string.Equals(tile.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(item.Name) && string.Equals(tile.Title, item.Name, StringComparison.OrdinalIgnoreCase))
        ).ToList();

        if (matched.Count > 0)
        {
            BatchUnpinTiles(matched);
        }
    }

    private void OnDrawerShellHideRequested(object? sender, EventArgs e)
    {
        HideScreen(restorePreviousFocus: false);
    }

    private bool IsCatalogItemPinned(CatalogItemModel item)
    {
        if (item == null) return false;
        return Tiles.Any(tile =>
            (!string.IsNullOrEmpty(item.TargetPath) && string.Equals(tile.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(item.Name) && string.Equals(tile.Title, item.Name, StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsFilePathPinned(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string norm = SidebarPinningService.NormalizeTarget(filePath);
        return Tiles.Any(tile =>
            !string.IsNullOrEmpty(tile.TargetPath) &&
            string.Equals(SidebarPinningService.NormalizeTarget(tile.TargetPath), norm, StringComparison.OrdinalIgnoreCase));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "WPF XAML event handler requires an instance method for BAML delegate binding.")]
    private void OnDrawerAppLaunchRequested(object? sender, CatalogItemModel item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.TargetPath))
            {
                ProcessLauncherService.LaunchTargetAsync(item.TargetPath, item.Arguments, displayName: item.Name);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MainWindow.OnDrawerAppLaunchRequested");
        }
    }

}
