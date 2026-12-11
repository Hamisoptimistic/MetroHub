using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Dialogs;
using MetroHub.Presentation.Messaging;
using MetroHub.Presentation.Themes;
using MetroHub.Presentation.Shaders;
using MetroHub.Widgets;

namespace MetroHub.Presentation.Controls;

public sealed partial class TileControl : UserControl, IShaderInputBlocker
{
    public static readonly RoutedEvent TileActivatedEvent = EventManager.RegisterRoutedEvent(
        nameof(TileActivated), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(TileControl));

    public static readonly RoutedEvent TileUnpinnedEvent = EventManager.RegisterRoutedEvent(
        nameof(TileUnpinned), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(TileControl));

    public static readonly RoutedEvent TileModifiedEvent = EventManager.RegisterRoutedEvent(
        nameof(TileModified), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(TileControl));

    public event RoutedEventHandler TileActivated
    {
        add => AddHandler(TileActivatedEvent, value);
        remove => RemoveHandler(TileActivatedEvent, value);
    }

    public event RoutedEventHandler TileUnpinned
    {
        add => AddHandler(TileUnpinnedEvent, value);
        remove => RemoveHandler(TileUnpinnedEvent, value);
    }

    public event RoutedEventHandler TileModified
    {
        add => AddHandler(TileModifiedEvent, value);
        remove => RemoveHandler(TileModifiedEvent, value);
    }


    private static readonly List<TileControl> s_activeTiles = new();
    private static readonly HashSet<TileControl> s_activeTileLookup = new();
    public static IReadOnlyList<TileControl> ActiveTiles => s_activeTiles;
    private static readonly object s_shaderMessengerToken = new();
    private static volatile bool s_tileHoverGlowEnabled;
    private static volatile bool s_widgetHoverGlowEnabled;
    private static volatile bool s_defaultColourfulTiles;
    private static volatile string s_edgeHighlightStyle = "White";

    static TileControl()
    {
        var current = SettingsService.Instance.Current;
        s_tileHoverGlowEnabled = current.EnableTileHoverGlow;
        s_widgetHoverGlowEnabled = current.EnableWidgetHoverGlow;
        s_defaultColourfulTiles = current.DefaultColourfulTiles;
        s_edgeHighlightStyle = current.EdgeHighlightStyle ?? "White";
        SettingsService.Instance.SettingChanged += OnAppearanceSettingChanged;
        SystemAccentColorService.AccentColorsUpdated += OnSystemAccentColorsUpdated;

        WeakReferenceMessenger.Default.Register<object, ShaderActiveChangedMessage>(
            s_shaderMessengerToken,
            static (_, m) => SetShaderActive(m.IsActive));
    }

    private static void OnSystemAccentColorsUpdated()
    {
        if (!string.Equals(s_edgeHighlightStyle, "SystemAccent", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RunOnUiThread(SyncActiveTileEdgeHighlights, "TileControl.SyncActiveTileEdgeHighlights");
    }

    private static void OnAppearanceSettingChanged(string propertyName)
    {
        if (propertyName is nameof(AppSettings.EnableTileHoverGlow) or nameof(AppSettings.EnableWidgetHoverGlow))
        {
            var current = SettingsService.Instance.Current;
            s_tileHoverGlowEnabled = current.EnableTileHoverGlow;
            s_widgetHoverGlowEnabled = current.EnableWidgetHoverGlow;
            RunOnUiThread(SyncActiveTileHoverGlow, "TileControl.SyncActiveTileHoverGlow");
        }
        else if (propertyName == nameof(AppSettings.DefaultColourfulTiles))
        {
            s_defaultColourfulTiles = SettingsService.Instance.Current.DefaultColourfulTiles;
            RunOnUiThread(SyncActiveTileColors, "TileControl.SyncActiveTileColors");
        }
        else if (propertyName == nameof(AppSettings.EdgeHighlightStyle))
        {
            s_edgeHighlightStyle = SettingsService.Instance.Current.EdgeHighlightStyle ?? "White";
            RunOnUiThread(SyncActiveTileEdgeHighlights, "TileControl.SyncActiveTileEdgeHighlights");
        }
    }

    private static void RunOnUiThread(Action action, string tag)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(action).FireAndForget(tag);
        }
        else
        {
            action();
        }
    }

    private static void SyncActiveTileHoverGlow()
    {
        for (int i = s_activeTiles.Count - 1; i >= 0; i--)
        {
            if (i < s_activeTiles.Count && !s_activeTiles[i].IsRadialFillGlowEnabled())
            {
                s_activeTiles[i].ClearRevealFill();
            }
        }
    }

    private static void SyncActiveTileColors()
    {
        for (int i = s_activeTiles.Count - 1; i >= 0; i--)
        {
            if (i < s_activeTiles.Count)
            {
                s_activeTiles[i].ApplyTileStyle(animate: true);
            }
        }
    }

    private static void SyncActiveTileEdgeHighlights()
    {
        for (int i = s_activeTiles.Count - 1; i >= 0; i--)
        {
            if (i < s_activeTiles.Count)
            {
                s_activeTiles[i].ApplyEdgeHighlightColor();
            }
        }
    }

    internal static (Color Primary, Color Secondary) ResolveEdgeHighlightColors(string? style, Color accentColor)
    {
        if (string.Equals(style, "SystemAccent", StringComparison.OrdinalIgnoreCase))
        {
            return (
                Color.FromArgb(0xFF, accentColor.R, accentColor.G, accentColor.B),
                Color.FromArgb(0x60, accentColor.R, accentColor.G, accentColor.B));
        }

        return (Colors.White, Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF));
    }

    private void ApplyEdgeHighlightColor()
    {
        if (RevealEdgeStop0 == null || RevealEdgeStop1 == null) return;

        var (primary, secondary) = ResolveEdgeHighlightColors(s_edgeHighlightStyle, SystemAccentColorService.CurrentAccentColor);
        if (RevealEdgeStop0.Color != primary) RevealEdgeStop0.Color = primary;
        if (RevealEdgeStop1.Color != secondary) RevealEdgeStop1.Color = secondary;
    }

    /// <summary>
    /// Indicates whether a live background shader effect is actively driving frames.
    /// </summary>
    public static bool IsShaderActive { get; private set; }

    /// <summary>
    /// Dynamically applies or removes BitmapCache on tile content hosts across all active tiles.
    /// </summary>
    public static void SetShaderActive(bool active)
    {
        if (IsShaderActive == active) return;
        IsShaderActive = active;

        for (int i = s_activeTiles.Count - 1; i >= 0; i--)
        {
            if (i < s_activeTiles.Count)
            {
                var tile = s_activeTiles[i];
                if (tile.Dispatcher.CheckAccess())
                {
                    tile.ApplyShaderCacheMode(true);
                }
                else
                {
                    tile.Dispatcher.InvokeAsync(() => tile.ApplyShaderCacheMode(true)).FireAndForget("TileControl.ApplyShaderCacheMode");
                }
            }
        }
    }

    public static void ClearActiveTiles()
    {
        s_activeTileLookup.Clear();
        s_activeTiles.Clear();
    }

    private static void RegisterActiveTile(TileControl tile)
    {
        if (s_activeTileLookup.Add(tile))
        {
            s_activeTiles.Add(tile);
            // Step 2: keep per-tile BitmapCache active on ContentClipHost so 100 Hz scrolling never re-rasterizes static tiles
            tile.ApplyShaderCacheMode(true);
        }
    }

    private static void UnregisterActiveTile(TileControl tile)
    {
        if (s_activeTileLookup.Remove(tile))
        {
            s_activeTiles.Remove(tile);
            tile.ApplyShaderCacheMode(false);
        }
    }

    public void ApplyShaderCacheMode(bool active)
    {
        if (ContentClipHost == null) return;

        if (active)
        {
            if (ContentClipHost.CacheMode is not BitmapCache)
            {
                ContentClipHost.CacheMode = new BitmapCache
                {
                    RenderAtScale = 1.0,
                    EnableClearType = false,
                    SnapsToDevicePixels = true
                };
            }
        }
        else
        {
            if (ContentClipHost.CacheMode != null)
            {
                ContentClipHost.CacheMode = null;
            }
        }
    }

    private static readonly QuadraticEase SharedTilePressEase = CreateFrozenQuadraticEase();

    private static QuadraticEase CreateFrozenQuadraticEase()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static DispatcherTimer? _revealSettleTimer;

    /// <summary>
    /// When true, ambient and hover reveal radial gradient animations/updates are suppressed
    /// during scrolling to eliminate animation allocation and GPU state churn.
    /// </summary>
    public static bool IsRevealSuppressed { get; private set; }

    /// <summary>
    /// Notifies TileControl that a scroll gesture or offset update is occurring.
    /// Immediately mutes all active reveals and schedules an un-suppress when scrolling settles.
    /// </summary>
    public static void SuppressRevealForScrolling()
    {
        if (_revealSettleTimer == null)
        {
            _revealSettleTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(130)
            };
            _revealSettleTimer.Tick += OnRevealSettleTimerTick;
        }

        _revealSettleTimer.Stop();
        _revealSettleTimer.Start();

        if (!IsRevealSuppressed)
        {
            SetRevealSuppressed(true);
        }
    }

    private static void OnRevealSettleTimerTick(object? sender, EventArgs e)
    {
        _revealSettleTimer?.Stop();
        SetRevealSuppressed(false);
    }

    public static void SetRevealSuppressed(bool suppressed)
    {
        if (IsRevealSuppressed == suppressed) return;
        IsRevealSuppressed = suppressed;

        if (suppressed)
        {
            for (int i = ActiveTiles.Count - 1; i >= 0; i--)
            {
                if (i < ActiveTiles.Count)
                {
                    ActiveTiles[i].SilenceReveals();
                }
            }
        }
        else
        {
            for (int i = ActiveTiles.Count - 1; i >= 0; i--)
            {
                if (i < ActiveTiles.Count && ActiveTiles[i].IsMouseOver)
                {
                    ActiveTiles[i].RestoreHoverReveal();
                    break;
                }
            }
        }
    }

    private bool IsRadialFillGlowEnabled()
    {
        return DataContext is TileModel { TileType: TileType.Widget }
            ? s_widgetHoverGlowEnabled
            : s_tileHoverGlowEnabled;
    }

    private void ClearRevealFill()
    {
        if (RevealFillBorder != null && RevealFillBorder.Opacity > 0)
        {
            RevealFillBorder.BeginAnimation(UIElement.OpacityProperty, null);
            RevealFillBorder.Opacity = 0.0;
        }
    }

    public void SilenceReveals()
    {
        ClearRevealFill();

        if (RevealEdgeBorder != null && RevealEdgeBorder.Opacity > 0)
        {
            RevealEdgeBorder.BeginAnimation(UIElement.OpacityProperty, null);
            RevealEdgeBorder.Opacity = 0.0;
        }
    }

    private void RestoreHoverReveal()
    {
        if (!IsLoaded || RootBorder == null) return;

        Point pos = Mouse.GetPosition(RootBorder);
        UpdateRevealPositions(pos);

        if (IsRadialFillGlowEnabled())
        {
            AnimateRevealFill(1.0, 150);
        }

        if (RevealEdgeBorder != null)
        {
            RevealEdgeBorder.BeginAnimation(UIElement.OpacityProperty, null);
            RevealEdgeBorder.Opacity = 1.0;
        }
    }

    public TileControl()
    {
        InitializeComponent();
        Loaded += (s, e) =>
        {
            if (IsVisible) RegisterActiveTile(this);
            ApplyTileStyle(animate: false);
            ApplyEdgeHighlightColor();
        };
        Unloaded += (s, e) =>
        {
            if (s_activeTargetTile == this)
            {
                DetachSharedContextMenu();
            }
            UnregisterActiveTile(this);
        };
        IsVisibleChanged += (s, e) =>
        {
            if (IsVisible)
            {
                RegisterActiveTile(this);
                ApplyTileStyle(animate: false);
                ApplyEdgeHighlightColor();
            }
            else
            {
                UnregisterActiveTile(this);
            }
        };
        DataContextChanged += (s, e) => ApplyTileStyle(animate: false);

        MouseEnter += OnMouseEnter;
        MouseLeave += OnMouseLeave;
        MouseMove += OnMouseMove;
        PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (IsRevealSuppressed) return;

        Point pos = e.GetPosition(RootBorder);
        UpdateRevealPositions(pos);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (IsRevealSuppressed) return;

        Point pos = e.GetPosition(RootBorder);
        UpdateRevealPositions(pos);

        if (IsRadialFillGlowEnabled())
        {
            AnimateRevealFill(1.0, 100);
        }

        RevealEdgeBorder.BeginAnimation(UIElement.OpacityProperty, null);
        RevealEdgeBorder.Opacity = 1.0;
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (IsRevealSuppressed)
        {
            ClearRevealFill();
            RevealEdgeBorder?.BeginAnimation(UIElement.OpacityProperty, null);
            if (RevealEdgeBorder != null) RevealEdgeBorder.Opacity = 0.0;
            return;
        }

        if (IsRadialFillGlowEnabled())
        {
            AnimateRevealFill(0.0, 200);
        }
        else
        {
            ClearRevealFill();
        }

        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = SharedTilePressEase
        };
        RevealEdgeBorder?.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void UpdateRevealPositions(Point pos)
    {
        if (RevealFillBrush != null && IsRadialFillGlowEnabled())
        {
            RevealFillBrush.Center = pos;
            RevealFillBrush.GradientOrigin = pos;
        }
        if (RevealEdgeBrush != null)
        {
            RevealEdgeBrush.Center = pos;
            RevealEdgeBrush.GradientOrigin = pos;
        }
    }

    private void AnimateRevealFill(double targetOpacity, int durationMs)
    {
        if (targetOpacity > 0 && !IsRadialFillGlowEnabled())
        {
            ClearRevealFill();
            return;
        }
        var anim = new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = SharedTilePressEase
        };
        RevealFillBorder?.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    public void UpdateAmbientReveal(Point mouseOnTile, double distance)
    {
        if (IsRevealSuppressed) return;

        if (IsMouseOver)
        {
            RevealEdgeBorder.Opacity = 1.0;
            return;
        }

        if (RevealEdgeBrush != null)
        {
            RevealEdgeBrush.Center = mouseOnTile;
            RevealEdgeBrush.GradientOrigin = mouseOnTile;
        }

        // Quadratic proximity falloff
        double factor = Math.Clamp(1.0 - (distance / 160.0), 0.0, 1.0);
        double targetOpacity = factor * factor;

        RevealEdgeBorder.BeginAnimation(UIElement.OpacityProperty, null);
        RevealEdgeBorder.Opacity = targetOpacity;
    }

    public void ClearAmbientReveal()
    {
        if (RevealEdgeBorder != null && RevealEdgeBorder.Opacity > 0 && (IsRevealSuppressed || !IsMouseOver))
        {
            RevealEdgeBorder.BeginAnimation(UIElement.OpacityProperty, null);
            RevealEdgeBorder.Opacity = 0.0;
        }
    }

    private static DateTime _lastControlLaunchTime = DateTime.MinValue;
    private static string? _lastControlLaunchPath;
    private static readonly Lock _controlLaunchLock = new();

    public static bool IsNoteTile(TileModel? tile) => tile?.IsNote ?? false;

    public void LaunchTile()
    {
        if (DataContext is TileModel tile)
        {
            if (tile.TileType == TileType.Widget)
            {
                if (tile.TileContent is IWidgetActionHandler actionHandler)
                {
                    actionHandler.OnPrimaryAction();
                }
                return;
            }

            if (IsNoteTile(tile))
            {
                Dialogs.NoteViewerDialog.Show(Window.GetWindow(this), tile);
                return;
            }

            if (string.IsNullOrWhiteSpace(tile.TargetPath)) return;

            lock (_controlLaunchLock)
            {
                var now = DateTime.UtcNow;
                if (string.Equals(_lastControlLaunchPath, tile.TargetPath, StringComparison.OrdinalIgnoreCase) &&
                    (now - _lastControlLaunchTime).TotalMilliseconds < 800)
                {
                    return;
                }
                _lastControlLaunchPath = tile.TargetPath;
                _lastControlLaunchTime = now;
            }

            ProcessLauncherService.LaunchTargetAsync(tile.TargetPath, tile.Arguments, tile.RunAsAdmin, tile.Title);
            RaiseEvent(new RoutedEventArgs(TileActivatedEvent, tile));
        }
    }

    public void AnimatePressDown()
    {
        if (DataContext is TileModel { TileType: TileType.Widget } tm && !string.Equals(tm.TargetPath, "stub", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var anim = new DoubleAnimation(TileScale.ScaleX, 0.95, TimeSpan.FromMilliseconds(50))
        {
            EasingFunction = SharedTilePressEase
        };
        TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    public void AnimateElevationLift()
    {
        var anim = new DoubleAnimation(TileScale.ScaleX, 1.04, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = SharedTilePressEase
        };
        TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);

        // Per-Monitor V2 DPI already scales BitmapCache natively, so RenderAtScale = 1.0
        // keeps ClearType crisp and avoids double-scaling (4x/16x texels) on scaled displays.
        RootBorder.CacheMode = new BitmapCache
        {
            RenderAtScale = 1.0,
            EnableClearType = true,
            SnapsToDevicePixels = true
        };
    }

    public void AnimateRelease(Action? onCompleted = null)
    {
        var animX = new DoubleAnimation(TileScale.ScaleX, 1.0, TimeSpan.FromMilliseconds(80))
        {
            EasingFunction = SharedTilePressEase
        };
        var animY = new DoubleAnimation(TileScale.ScaleY, 1.0, TimeSpan.FromMilliseconds(80))
        {
            EasingFunction = SharedTilePressEase
        };

        bool completedFired = false;
        void OnAnimationDone()
        {
            if (completedFired) return;
            completedFired = true;

            TileScale.ScaleX = 1.0;
            TileScale.ScaleY = 1.0;
            TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootBorder.CacheMode = null;
            onCompleted?.Invoke();
        }

        animX.Completed += (s, e) => OnAnimationDone();

        TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, animX);
        TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, animY);
    }

    internal static bool ResolveIsColourful(string? tileStyle, bool defaultColourfulTiles)
    {
        if (string.Equals(tileStyle, "Colourful", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(tileStyle, "Glass", StringComparison.OrdinalIgnoreCase)) return false;
        return defaultColourfulTiles;
    }

    public void ApplyTileStyle(bool animate)
    {
        if (DataContext is not TileModel tile) return;

        Color targetColor;
        if (tile.TileType == TileType.Widget)
        {
            targetColor = ColorExtractorService.GetDefaultGlassColor();
        }
        else if (ResolveIsColourful(tile.TileStyle, s_defaultColourfulTiles))
        {
            if (string.IsNullOrWhiteSpace(tile.AccentColor))
            {
                tile.AccentColor = ColorExtractorService.GetFallbackSystemAccentHex();
                var iconPath = tile.IconPath;
                if (!string.IsNullOrWhiteSpace(iconPath))
                {
                    Task.Run(() =>
                    {
                        var hex = ColorExtractorService.ExtractAccentColor(iconPath);
                        if (App.Current?.Dispatcher is { } dispatcher)
                        {
                            dispatcher.InvokeAsync(() =>
                            {
                                if (DataContext == tile)
                                {
                                    tile.AccentColor = hex;
                                    ApplyTileStyle(animate: true);
                                }
                            }).FireAndForget("TileControl.ApplyExtractedAccentColor");
                        }
                    }).FireAndForget("TileControl.ExtractAccentColor");
                }
            }
            targetColor = ColorExtractorService.GetTintedColor(tile.AccentColor);
        }
        else
        {
            targetColor = ColorExtractorService.GetDefaultGlassColor();
        }

        if (RootBorder.Background is not SolidColorBrush currentBrush || currentBrush.IsFrozen)
        {
            RootBorder.Background = new SolidColorBrush(targetColor);
            return;
        }

        if (!animate)
        {
            currentBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            currentBrush.Color = targetColor;
        }
        else
        {
            var anim = new ColorAnimation
            {
                To = targetColor,
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = SharedTilePressEase
            };
            currentBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        }
    }

    #region Lazy Shared ContextMenu Realization

    private static ContextMenu? s_sharedContextMenu;
    private static TileControl? s_activeTargetTile;

    private static MenuItem? s_resizeMenuItem;
    private static MenuItem? s_styleMenuItem;
    private static MenuItem? s_styleDefaultMenuItem;
    private static MenuItem? s_styleGlassMenuItem;
    private static MenuItem? s_styleColourfulMenuItem;
    private static MenuItem? s_groupMenuItem;
    private static MenuItem? s_addToGroupMenuItem;
    private static MenuItem? s_moveToWorkspaceMenuItem;
    private static Separator? s_singleAppSeparator;
    private static MenuItem? s_editMenuItem;
    private static MenuItem? s_copyLinkOrTextMenuItem;
    private static MenuItem? s_runAdminMenuItem;
    private static MenuItem? s_openLocationMenuItem;
    private static MenuItem? s_shareMenuItem;
    private static Separator? s_unpinSeparator;
    private static MenuItem? s_pinToSidebarMenuItem;
    private static Wpf.Ui.Controls.SymbolIcon? s_pinToSidebarIcon;
    private static MenuItem? s_unpinMenuItem;
    private static MenuItem? s_deleteMenuItem;

    private static MenuItem CreateMenuItem(
        string header,
        SymbolRegular symbol,
        RoutedEventHandler? onClick = null,
        bool isCheckable = false,
        bool isDestructive = false,
        Wpf.Ui.Controls.SymbolIcon? icon = null)
    {
        icon ??= new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = symbol,
            FontSize = 18
        };
        icon.SetResourceReference(Control.ForegroundProperty, isDestructive ? "StatusErrorBrush" : "TextSecondaryBrush");

        var item = new MenuItem
        {
            Header = header,
            Icon = icon,
            IsCheckable = isCheckable
        };

        if (isDestructive)
        {
            item.SetResourceReference(Control.ForegroundProperty, "StatusErrorBrush");
        }

        if (onClick != null)
        {
            item.Click += onClick;
        }

        return item;
    }

    private static ContextMenu GetOrCreateSharedContextMenu()
    {
        if (s_sharedContextMenu != null) return s_sharedContextMenu;

        s_sharedContextMenu = new ContextMenu();
        s_sharedContextMenu.Closed += OnSharedContextMenuClosed;

        s_resizeMenuItem = CreateMenuItem("Resize", SymbolRegular.ResizeLarge16);

        s_styleDefaultMenuItem = new MenuItem { Header = "Auto (From Settings)", IsCheckable = true };
        s_styleDefaultMenuItem.Click += OnSharedStyleDefaultClick;

        s_styleGlassMenuItem = new MenuItem { Header = "Glass", IsCheckable = true };
        s_styleGlassMenuItem.Click += OnSharedStyleGlassClick;

        s_styleColourfulMenuItem = new MenuItem { Header = "Colourful", IsCheckable = true };
        s_styleColourfulMenuItem.Click += OnSharedStyleColourfulClick;

        s_styleMenuItem = CreateMenuItem("Style", SymbolRegular.PaintBrush16);
        s_styleMenuItem.Items.Add(s_styleDefaultMenuItem);
        s_styleMenuItem.Items.Add(s_styleGlassMenuItem);
        s_styleMenuItem.Items.Add(s_styleColourfulMenuItem);

        s_groupMenuItem = CreateMenuItem("Create Group from Tiles", SymbolRegular.FolderAdd24, OnSharedGroupTilesClick);
        s_addToGroupMenuItem = CreateMenuItem("Add to Group", SymbolRegular.FolderArrowRight24);
        s_moveToWorkspaceMenuItem = CreateMenuItem("Move to Workspace", SymbolRegular.ArrowRight24);
        s_singleAppSeparator = new Separator();
        s_editMenuItem = CreateMenuItem("Edit...", SymbolRegular.Edit24, OnSharedEditClick);
        s_copyLinkOrTextMenuItem = CreateMenuItem("Copy Link", SymbolRegular.Copy24, OnSharedCopyLinkOrTextClick);
        s_runAdminMenuItem = CreateMenuItem("Run as Administrator", SymbolRegular.Shield32, OnSharedRunAsAdminClick);
        s_openLocationMenuItem = CreateMenuItem("Open File Location", SymbolRegular.FolderOpenVertical20, OnSharedOpenFileLocationClick);
        s_shareMenuItem = CreateMenuItem("Share...", SymbolRegular.Share24, OnSharedShareClick);
        s_shareMenuItem.Visibility = Visibility.Collapsed;

        s_unpinSeparator = new Separator();

        s_pinToSidebarIcon = new Wpf.Ui.Controls.SymbolIcon { Symbol = SymbolRegular.Pin24, FontSize = 18 };
        s_pinToSidebarIcon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        s_pinToSidebarMenuItem = CreateMenuItem("Pin to Sidebar", SymbolRegular.Pin24, OnSharedPinToSidebarClick, icon: s_pinToSidebarIcon);

        s_unpinMenuItem = CreateMenuItem("Unpin from MetroHub", SymbolRegular.PinOff24, OnSharedUnpinClick, isDestructive: true);
        s_deleteMenuItem = CreateMenuItem("Delete", SymbolRegular.Delete24, OnSharedDeleteClick, isDestructive: true);

        s_sharedContextMenu.Items.Add(s_resizeMenuItem);
        s_sharedContextMenu.Items.Add(s_styleMenuItem);
        s_sharedContextMenu.Items.Add(s_groupMenuItem);
        s_sharedContextMenu.Items.Add(s_addToGroupMenuItem);
        s_sharedContextMenu.Items.Add(s_moveToWorkspaceMenuItem);
        s_sharedContextMenu.Items.Add(s_singleAppSeparator);
        s_sharedContextMenu.Items.Add(s_editMenuItem);
        s_sharedContextMenu.Items.Add(s_copyLinkOrTextMenuItem);
        s_sharedContextMenu.Items.Add(s_runAdminMenuItem);
        s_sharedContextMenu.Items.Add(s_openLocationMenuItem);
        s_sharedContextMenu.Items.Add(s_shareMenuItem);
        s_sharedContextMenu.Items.Add(s_unpinSeparator);
        s_sharedContextMenu.Items.Add(s_pinToSidebarMenuItem);
        s_sharedContextMenu.Items.Add(s_unpinMenuItem);
        s_sharedContextMenu.Items.Add(s_deleteMenuItem);

        return s_sharedContextMenu;
    }

    private static void AttachSharedContextMenu(TileControl tile)
    {
        var menu = GetOrCreateSharedContextMenu();

        if (s_activeTargetTile != null && !ReferenceEquals(s_activeTargetTile, tile))
        {
            s_activeTargetTile.RootBorder.ContextMenu = null;
        }

        s_activeTargetTile = tile;
        tile.RootBorder.ContextMenu = menu;
    }

    private static void DetachSharedContextMenu()
    {
        if (s_sharedContextMenu != null && s_sharedContextMenu.IsOpen)
        {
            s_sharedContextMenu.IsOpen = false;
        }
        if (s_activeTargetTile != null)
        {
            s_activeTargetTile.RootBorder.ContextMenu = null;
            s_activeTargetTile = null;
        }
    }

    private static void OnSharedContextMenuClosed(object sender, RoutedEventArgs e)
    {
        if (s_sharedContextMenu != null)
        {
            var dynamicItems = s_sharedContextMenu.Items.OfType<FrameworkElement>()
                .Where(m => (string?)m.Tag == "WidgetCustomMenu")
                .ToList();
            foreach (var item in dynamicItems)
            {
                s_sharedContextMenu.Items.Remove(item);
            }
        }

        if (sender is ContextMenu cm && cm.PlacementTarget is FrameworkElement pt)
        {
            if (s_activeTargetTile != null && ReferenceEquals(pt, s_activeTargetTile.RootBorder))
            {
                s_activeTargetTile.RootBorder.ContextMenu = null;
                s_activeTargetTile = null;
            }
            else
            {
                pt.ContextMenu = null;
            }
        }
        else if (s_activeTargetTile != null)
        {
            s_activeTargetTile.RootBorder.ContextMenu = null;
            s_activeTargetTile = null;
        }
    }

    #endregion

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift))
        {
            AttachSharedContextMenu(this);
        }
    }

    private void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not TileModel tile) return;

        // If tile is not currently selected, clear other selections and select this one
        if (!tile.IsSelected)
        {
            WeakReferenceMessenger.Default.Send(new TileClearSelectionMessage());
            tile.IsSelected = true;
        }

        AttachSharedContextMenu(this);
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (DataContext is not TileModel tile) return;

        AttachSharedContextMenu(this);

        if (!tile.IsSelected)
        {
            WeakReferenceMessenger.Default.Send(new TileClearSelectionMessage());
            tile.IsSelected = true;
        }

        var selectedTiles = CanvasMessenger.GetSelectedTiles();
        int selectedCount = selectedTiles.Count;
        if (tile.IsSelected && selectedCount > 1)
        {
            if (s_resizeMenuItem != null) s_resizeMenuItem.Header = "Resize";
            if (s_styleMenuItem != null) s_styleMenuItem.Header = "Style";
            if (s_groupMenuItem != null) s_groupMenuItem.Header = "Create Group from Tiles";
            if (s_addToGroupMenuItem != null) s_addToGroupMenuItem.Header = "Add to Group";
            if (s_moveToWorkspaceMenuItem != null)
            {
                s_moveToWorkspaceMenuItem.Header = $"Move {selectedCount} Tiles to Workspace";
            }
            if (s_unpinMenuItem != null) s_unpinMenuItem.Header = "Unpin from MetroHub";

            if (s_editMenuItem != null) s_editMenuItem.Visibility = Visibility.Collapsed;
            if (s_copyLinkOrTextMenuItem != null) s_copyLinkOrTextMenuItem.Visibility = Visibility.Collapsed;
            if (s_runAdminMenuItem != null) s_runAdminMenuItem.Visibility = Visibility.Collapsed;
            if (s_openLocationMenuItem != null) s_openLocationMenuItem.Visibility = Visibility.Collapsed;
            if (s_singleAppSeparator != null) s_singleAppSeparator.Visibility = Visibility.Collapsed;
            if (s_shareMenuItem != null) s_shareMenuItem.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (s_resizeMenuItem != null) s_resizeMenuItem.Header = "Resize";
            if (s_styleMenuItem != null) s_styleMenuItem.Header = "Style";
            if (s_groupMenuItem != null) s_groupMenuItem.Header = "Create Group from Tiles";
            if (s_addToGroupMenuItem != null) s_addToGroupMenuItem.Header = "Add to Group";
            if (s_moveToWorkspaceMenuItem != null)
            {
                s_moveToWorkspaceMenuItem.Header = "Move to Workspace";
            }
            if (s_unpinMenuItem != null) s_unpinMenuItem.Header = "Unpin from MetroHub";

            if (s_singleAppSeparator != null) s_singleAppSeparator.Visibility = Visibility.Visible;
        }

        // Widget-specific context menu adaptation: remove all prior dynamic items
        if (s_sharedContextMenu != null)
        {
            var priorDynamicItems = s_sharedContextMenu.Items.OfType<FrameworkElement>()
                .Where(m => (string?)m.Tag == "WidgetCustomMenu")
                .ToList();
            foreach (var item in priorDynamicItems)
            {
                s_sharedContextMenu.Items.Remove(item);
            }
        }

        if (tile.TileType == TileType.Widget)
        {
            if (s_editMenuItem != null) s_editMenuItem.Visibility = Visibility.Collapsed;
            if (s_copyLinkOrTextMenuItem != null) s_copyLinkOrTextMenuItem.Visibility = Visibility.Collapsed;
            if (s_runAdminMenuItem != null) s_runAdminMenuItem.Visibility = Visibility.Collapsed;
            if (s_openLocationMenuItem != null) s_openLocationMenuItem.Visibility = Visibility.Collapsed;
            if (s_singleAppSeparator != null) s_singleAppSeparator.Visibility = Visibility.Collapsed;
            if (s_shareMenuItem != null) s_shareMenuItem.Visibility = Visibility.Collapsed;
            if (s_styleMenuItem != null) s_styleMenuItem.Visibility = Visibility.Collapsed;
            if (s_unpinSeparator != null) s_unpinSeparator.Visibility = Visibility.Visible;
            if (s_groupMenuItem != null) s_groupMenuItem.Visibility = Visibility.Collapsed;
            if (s_deleteMenuItem != null) s_deleteMenuItem.Visibility = Visibility.Collapsed;

            if (tile.TileContent is IWidgetContextMenuProvider menuProvider && s_sharedContextMenu != null)
            {
                var customItems = menuProvider.GetContextMenuItems()?.ToList();
                if (customItems != null && customItems.Count > 0)
                {
                    int insertIdx = 1;
                    foreach (var item in customItems)
                    {
                        item.Tag = "WidgetCustomMenu";
                        s_sharedContextMenu.Items.Insert(insertIdx++, item);
                    }
                    s_sharedContextMenu.Items.Insert(insertIdx, new Separator { Tag = "WidgetCustomMenu" });
                }
            }
        }
        else
        {
            bool isWebUrl = tile.TileType == TileType.WebUrl;
            bool isNote = tile.IsNote;
            bool isImage = tile.IsImage;
            bool isSpecialItem = isWebUrl || isNote || isImage;

            if (selectedCount <= 1)
            {
                if (s_editMenuItem != null)
                {
                    s_editMenuItem.Visibility = (isWebUrl || isNote) ? Visibility.Visible : Visibility.Collapsed;
                    if (isWebUrl) s_editMenuItem.Header = "Edit Web Link...";
                    else if (isNote) s_editMenuItem.Header = "Edit Note...";
                }

                if (s_copyLinkOrTextMenuItem != null)
                {
                    s_copyLinkOrTextMenuItem.Visibility = isSpecialItem ? Visibility.Visible : Visibility.Collapsed;
                    if (isWebUrl) s_copyLinkOrTextMenuItem.Header = "Copy Link";
                    else if (isNote) s_copyLinkOrTextMenuItem.Header = "Copy Text";
                    else if (isImage) s_copyLinkOrTextMenuItem.Header = "Copy Image";
                }

                if (s_singleAppSeparator != null) s_singleAppSeparator.Visibility = Visibility.Visible;
                if (s_runAdminMenuItem != null) s_runAdminMenuItem.Visibility = isSpecialItem ? Visibility.Collapsed : Visibility.Visible;
                if (s_openLocationMenuItem != null) s_openLocationMenuItem.Visibility = isWebUrl ? Visibility.Collapsed : Visibility.Visible;
                if (s_shareMenuItem != null)
                {
                    s_shareMenuItem.Visibility = WindowsShareService.CanShare(tile) ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            else
            {
                if (s_editMenuItem != null) s_editMenuItem.Visibility = Visibility.Collapsed;
                if (s_copyLinkOrTextMenuItem != null) s_copyLinkOrTextMenuItem.Visibility = Visibility.Collapsed;
                if (s_singleAppSeparator != null) s_singleAppSeparator.Visibility = Visibility.Collapsed;
                if (s_runAdminMenuItem != null) s_runAdminMenuItem.Visibility = Visibility.Collapsed;
                if (s_openLocationMenuItem != null) s_openLocationMenuItem.Visibility = Visibility.Collapsed;
                if (s_shareMenuItem != null) s_shareMenuItem.Visibility = Visibility.Collapsed;
            }
            if (s_styleMenuItem != null) s_styleMenuItem.Visibility = Visibility.Visible;
            if (s_unpinSeparator != null) s_unpinSeparator.Visibility = Visibility.Visible;
            if (s_groupMenuItem != null)
            {
                s_groupMenuItem.Visibility = selectedTiles.Any(t => t.TileType == TileType.Widget)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            bool isGlass = string.Equals(tile.TileStyle, "Glass", StringComparison.OrdinalIgnoreCase);
            bool isColourful = string.Equals(tile.TileStyle, "Colourful", StringComparison.OrdinalIgnoreCase);
            bool isAuto = !isGlass && !isColourful;
            if (s_styleDefaultMenuItem != null)
            {
                s_styleDefaultMenuItem.IsCheckable = true;
                s_styleDefaultMenuItem.IsChecked = isAuto;
            }
            if (s_styleGlassMenuItem != null)
            {
                s_styleGlassMenuItem.IsCheckable = true;
                s_styleGlassMenuItem.IsChecked = isGlass;
            }
            if (s_styleColourfulMenuItem != null)
            {
                s_styleColourfulMenuItem.IsCheckable = true;
                s_styleColourfulMenuItem.IsChecked = isColourful;
            }

            if (s_deleteMenuItem != null)
            {
                bool canDelete = selectedCount > 1
                    ? selectedTiles.All(t => t.IsPastedAsset)
                    : tile.IsPastedAsset;
                s_deleteMenuItem.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
                s_deleteMenuItem.Header = "Delete";
            }
        }

        PopulateResizeSubmenu(tile);
        PopulateAddToGroupSubmenu();
        PopulateMoveToWorkspaceSubmenu(tile, selectedTiles);
        var rail = CanvasMessenger.GetSidebarRail();
        ConfigureSidebarPinMenuItem(tile, rail, selectedTiles);
    }

    private static void ConfigureSidebarPinMenuItem(TileModel tile, ISidebarShortcutStore? store, IReadOnlyList<TileModel> selectedTiles)
    {
        if (s_pinToSidebarMenuItem == null) return;

        var (isVisible, isPinned, eligibleCount) = SidebarPinningService.GetPinState(store, tile, selectedTiles);

        if (!isVisible)
        {
            s_pinToSidebarMenuItem.Visibility = Visibility.Collapsed;
            return;
        }

        s_pinToSidebarMenuItem.Visibility = Visibility.Visible;

        if (isPinned)
        {
            s_pinToSidebarMenuItem.Header = eligibleCount > 1 ? "Unpin Selected Tiles from Sidebar" : "Unpin from Sidebar";
            if (s_pinToSidebarIcon != null) s_pinToSidebarIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.PinOff24;
        }
        else
        {
            s_pinToSidebarMenuItem.Header = eligibleCount > 1 ? $"Pin {eligibleCount} Tiles to Sidebar" : "Pin to Sidebar";
            if (s_pinToSidebarIcon != null) s_pinToSidebarIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Pin24;
        }
    }

    private static void PopulateResizeSubmenu(TileModel tile)
    {
        if (s_resizeMenuItem == null) return;
        s_resizeMenuItem.Items.Clear();

        // Phase 0.3: If tile is a widget and declares allowed sizes via IWidgetViewModel, dynamically populate from them:
        if (tile.TileType == TileType.Widget && tile.TileContent is IWidgetViewModel widgetVm && widgetVm.AllowedSizes?.Count > 0)
        {
            if (widgetVm.AllowedSizes.Count <= 1)
            {
                s_resizeMenuItem.Visibility = Visibility.Collapsed;
                return;
            }

            // Universal rule: Order resize submenu strictly from smallest to largest footprint
            var sortedSizes = widgetVm.AllowedSizes
                .OrderBy(s => s.SpanX * s.SpanY)
                .ThenBy(s => s.SpanX)
                .ThenBy(s => s.SpanY)
                .ToList();

            foreach (var size in sortedSizes)
            {
                var item = new MenuItem
                {
                    Header = size.DisplayName,
                    IsCheckable = true,
                    IsChecked = (tile.SpanX == size.SpanX && tile.SpanY == size.SpanY)
                };
                int spanX = size.SpanX;
                int spanY = size.SpanY;
                item.Click += (s, e) => SharedResizeTileTo(spanX, spanY);
                s_resizeMenuItem.Items.Add(item);
            }
            s_resizeMenuItem.Visibility = Visibility.Visible;
            return;
        }

        // App tiles keep their existing three-option behavior, strictly ordered from smallest to largest:
        // Small (1x1 = 1) -> Medium (2x2 = 4) -> Wide (4x2 = 8)
        var smallItem = new MenuItem
        {
            Header = "Small (1x1)",
            IsCheckable = true,
            IsChecked = (tile.SpanX == 1 && tile.SpanY == 1)
        };
        smallItem.Click += (s, e) => SharedResizeTileTo(1, 1);

        var mediumItem = new MenuItem
        {
            Header = "Medium (2x2)",
            IsCheckable = true,
            IsChecked = (tile.SpanX == 2 && tile.SpanY == 2)
        };
        mediumItem.Click += (s, e) => SharedResizeTileTo(2, 2);

        var wideItem = new MenuItem
        {
            Header = "Wide (4x2)",
            IsCheckable = true,
            IsChecked = (tile.SpanX == 4 && tile.SpanY == 2)
        };
        wideItem.Click += (s, e) => SharedResizeTileTo(4, 2);

        s_resizeMenuItem.Items.Add(smallItem);
        s_resizeMenuItem.Items.Add(mediumItem);
        s_resizeMenuItem.Items.Add(wideItem);
        s_resizeMenuItem.Visibility = Visibility.Visible;
    }

    private static void PopulateAddToGroupSubmenu()
    {
        if (s_addToGroupMenuItem == null) return;

        s_addToGroupMenuItem.Items.Clear();

        var groups = CanvasMessenger.GetGroups();
        if (groups.Count == 0)
        {
            var emptyItem = new MenuItem
            {
                Header = "(No groups available)",
                IsEnabled = false
            };
            s_addToGroupMenuItem.Items.Add(emptyItem);
            s_addToGroupMenuItem.IsEnabled = false;
            return;
        }

        s_addToGroupMenuItem.IsEnabled = true;

        foreach (var group in groups)
        {
            var item = new MenuItem();
            string baseTitle = string.IsNullOrWhiteSpace(group.Title) ? "Untitled Group" : group.Title;

            if (group.IsLocked)
            {
                var redBrush = ThemeTokens.StatusErrorBrush;

                var headerBlock = new TextBlock
                {
                    Text = $"{baseTitle} (Locked)",
                    Foreground = redBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                item.Header = headerBlock;
                item.Foreground = redBrush;
                item.Icon = new Wpf.Ui.Controls.SymbolIcon
                {
                    Symbol = Wpf.Ui.Controls.SymbolRegular.LockClosed24,
                    FontSize = 20,
                    Foreground = redBrush
                };
                item.IsEnabled = false;
                ToolTipService.SetShowOnDisabled(item, true);
                item.ToolTip = "This group is locked.";
            }
            else
            {
                item.Header = baseTitle;
                item.Cursor = Cursors.Hand;

                if (!string.IsNullOrWhiteSpace(group.HeaderColor))
                {
                    try
                    {
                        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(group.HeaderColor);
                        var ellipse = new System.Windows.Shapes.Ellipse
                        {
                            Width = 14,
                            Height = 14,
                            Fill = new System.Windows.Media.SolidColorBrush(color)
                        };
                        item.Icon = ellipse;
                    }
                    catch (Exception ex)
                    {
                        Safe.Ignore(ex, "TileControl.ConvertHeaderColor");
                        item.Icon = new Wpf.Ui.Controls.SymbolIcon
                        {
                            Symbol = Wpf.Ui.Controls.SymbolRegular.Folder24,
                            FontSize = 20
                        };
                    }
                }
                else
                {
                    item.Icon = new Wpf.Ui.Controls.SymbolIcon
                    {
                        Symbol = Wpf.Ui.Controls.SymbolRegular.Folder24,
                        FontSize = 20
                    };
                }

                var targetGroup = group;
                item.Click += (s, e) =>
                {
                    var targets = CanvasMessenger.GetSelectedTiles();
                    if (targets.Count == 0 && s_activeTargetTile?.DataContext is TileModel currentTile)
                    {
                        targets = new List<TileModel> { currentTile };
                    }
                    WeakReferenceMessenger.Default.Send(new TileAddToGroupMessage(targets, targetGroup));
                };
            }

            s_addToGroupMenuItem.Items.Add(item);
        }
    }

    private static void PopulateMoveToWorkspaceSubmenu(TileModel tile, IReadOnlyList<TileModel> selectedTiles)
    {
        if (s_moveToWorkspaceMenuItem == null) return;

        s_moveToWorkspaceMenuItem.Items.Clear();

        var wm = WorkspaceManager.Instance;
        var activeWs = wm.ActiveWorkspace;
        var destinationWorkspaces = wm.Workspaces
            .Where(w => activeWs == null || !string.Equals(w.Id, activeWs.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.Order)
            .ToList();

        if (destinationWorkspaces.Count == 0)
        {
            var emptyItem = new MenuItem
            {
                Header = "(No other workspaces)",
                IsEnabled = false
            };
            s_moveToWorkspaceMenuItem.Items.Add(emptyItem);
            s_moveToWorkspaceMenuItem.IsEnabled = false;
            return;
        }

        s_moveToWorkspaceMenuItem.IsEnabled = true;

        foreach (var ws in destinationWorkspaces)
        {
            var wsIcon = new Wpf.Ui.Controls.SymbolIcon
            {
                Symbol = Wpf.Ui.Controls.SymbolRegular.Desktop24,
                FontSize = 18
            };
            wsIcon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");

            var item = new MenuItem
            {
                Header = ws.Name,
                Icon = wsIcon
            };

            string targetWsId = ws.Id;
            item.Click += (s, e) =>
            {
                var activeTile = s_activeTargetTile?.DataContext as TileModel ?? tile;
                var tilesToMove = selectedTiles.Count > 0 && selectedTiles.Contains(activeTile)
                    ? selectedTiles.ToList()
                    : new List<TileModel> { activeTile };

                foreach (var t in tilesToMove)
                {
                    WorkspaceManager.Instance.MoveTileToWorkspace(t, targetWsId);
                }
            };

            s_moveToWorkspaceMenuItem.Items.Add(item);
        }
    }

    private static void OnSharedGroupTilesClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileCreateGroupMessage(tile));
        }
    }

    private static void OnSharedStyleDefaultClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchStyleMessage("Default", tile));
        }
    }

    private static void OnSharedStyleGlassClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchStyleMessage("Glass", tile));
        }
    }

    private static void OnSharedStyleColourfulClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchStyleMessage("Colourful", tile));
        }
    }

    private void OnToggleLockClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is TileModel tile)
        {
            tile.IsLocked = !tile.IsLocked;
            RaiseEvent(new TileModifiedEventArgs(TileModifiedEvent, tile, isResize: false));
        }
    }

    private void OnResizeSmallClick(object sender, RoutedEventArgs e) => ResizeTileTo(1, 1);
    private void OnResizeMediumClick(object sender, RoutedEventArgs e) => ResizeTileTo(2, 2);
    private void OnResizeWideClick(object sender, RoutedEventArgs e) => ResizeTileTo(4, 2);

    private void ResizeTileTo(int newSpanX, int newSpanY)
    {
        if (DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchResizeMessage(newSpanX, newSpanY, tile));
        }
    }

    private static void SharedResizeTileTo(int newSpanX, int newSpanY)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchResizeMessage(newSpanX, newSpanY, tile));
        }
    }

    public void AnimateResize(int oldSpanX, int oldSpanY, int newSpanX, int newSpanY)
    {
        double oldW = (oldSpanX * 64) - 8;
        double oldH = (oldSpanY * 64) - 8;
        double newW = (newSpanX * 64) - 8;
        double newH = (newSpanY * 64) - 8;

        var animW = new DoubleAnimation(oldW, newW, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        var animH = new DoubleAnimation(oldH, newH, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };

        animW.Completed += (s, e) =>
        {
            RootBorder.Width = newW;
            RootBorder.BeginAnimation(FrameworkElement.WidthProperty, null);
        };
        animH.Completed += (s, e) =>
        {
            RootBorder.Height = newH;
            RootBorder.BeginAnimation(FrameworkElement.HeightProperty, null);
        };

        RootBorder.BeginAnimation(FrameworkElement.WidthProperty, animW);
        RootBorder.BeginAnimation(FrameworkElement.HeightProperty, animH);
    }

    private static void OnSharedRunAsAdminClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile && !string.IsNullOrWhiteSpace(tile.TargetPath))
        {
            ProcessLauncherService.LaunchTargetAsync(tile.TargetPath, tile.Arguments, runAsAdmin: true, displayName: tile.Title);
            s_activeTargetTile.RaiseEvent(new RoutedEventArgs(TileActivatedEvent, tile));
        }
    }

    private static void OnSharedOpenFileLocationClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile && !string.IsNullOrWhiteSpace(tile.TargetPath))
        {
            try
            {
                string target = IconExtractorService.ResolveShortcutTarget(tile.TargetPath);
                if (File.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "TileControl.OpenFolder");
            }
        }
    }

    private static void OnSharedShareClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            var ownerWindow = Window.GetWindow(s_activeTargetTile) ?? Application.Current?.MainWindow;
            IntPtr hwnd = ownerWindow != null ? new WindowInteropHelper(ownerWindow).Handle : IntPtr.Zero;
            WindowsShareService.ShowShareUI(tile, hwnd);
        }
    }

    private static void OnSharedPinToSidebarClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileToggleSidebarPinMessage(tile));
        }
    }

    private static void OnSharedUnpinClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchUnpinMessage(tile));
        }
    }

    private static void OnSharedDeleteClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is TileModel tile)
        {
            WeakReferenceMessenger.Default.Send(new TileBatchDeleteMessage(tile));
        }
    }

    private static void OnSharedEditClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is not TileModel tile) return;

        if (tile.TileType == TileType.WebUrl)
        {
            var owner = Window.GetWindow(s_activeTargetTile) ?? Application.Current?.MainWindow;
            var result = WebLinkDialog.ShowEdit(owner, tile.TargetPath, tile.Title, tile.IconPath);
            if (result != null)
            {
                tile.TargetPath = result.Url;
                tile.Title = result.Title;
                if (!string.IsNullOrWhiteSpace(result.IconPath))
                {
                    tile.IconPath = null;
                    tile.IconPath = result.IconPath;
                    tile.AccentColor = ColorExtractorService.ExtractAccentColor(result.IconPath);
                }
                s_activeTargetTile.ApplyTileStyle(animate: false);
                s_activeTargetTile.RaiseEvent(new TileModifiedEventArgs(TileModifiedEvent, tile, isResize: false));
            }
        }
        else if (tile.IsNote)
        {
            if (!string.IsNullOrWhiteSpace(tile.TargetPath) && File.Exists(tile.TargetPath))
            {
                try
                {
                    ProcessLauncherService.LaunchTargetAsync(tile.TargetPath, null, false, tile.Title);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "TileControl: Failed to launch note in editor");
                }
            }
        }
    }

    private static void OnSharedCopyLinkOrTextClick(object sender, RoutedEventArgs e)
    {
        if (s_activeTargetTile?.DataContext is not TileModel tile) return;

        try
        {
            if (tile.TileType == TileType.WebUrl)
            {
                string url = !string.IsNullOrWhiteSpace(tile.TargetPath) ? tile.TargetPath : (tile.Arguments ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    Clipboard.SetText(url);
                }
            }
            else if (tile.IsNote)
            {
                if (!string.IsNullOrWhiteSpace(tile.TargetPath) && File.Exists(tile.TargetPath))
                {
                    string text = File.ReadAllText(tile.TargetPath);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        Clipboard.SetText(text);
                    }
                }
            }
            else if (tile.IsImage)
            {
                string? imagePath = File.Exists(tile.TargetPath) ? tile.TargetPath : (File.Exists(tile.IconPath) ? tile.IconPath : null);
                if (!string.IsNullOrWhiteSpace(imagePath))
                {
                    SafeClipboard.TrySetImageFile(imagePath);
                }
                else if (!string.IsNullOrWhiteSpace(tile.TargetPath))
                {
                    Clipboard.SetText(tile.TargetPath);
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "TileControl: Failed to copy tile content to clipboard");
        }
    }
}

public sealed class TileModifiedEventArgs : RoutedEventArgs
{
    public TileModel Tile { get; }
    public int OldSpanX { get; }
    public int OldSpanY { get; }
    public bool IsResize { get; }

    public TileModifiedEventArgs(RoutedEvent routedEvent, TileModel tile, int oldSpanX = 0, int oldSpanY = 0, bool isResize = false)
        : base(routedEvent, tile)
    {
        Tile = tile;
        OldSpanX = oldSpanX;
        OldSpanY = oldSpanY;
        IsResize = isResize;
    }
}

