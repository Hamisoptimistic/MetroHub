using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using MetroHub.Core.Models;
using MetroHub.Core.Messaging;
using MetroHub.Core.Services;
using MetroHub.Core.Services.Catalog;
using MetroHub.Presentation.Controls;
using MetroHub.Presentation.Views;
using MetroHub.Presentation.Messaging;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Themes;
using MetroHub.Widgets.Messaging;
using MetroHub.Core.Search;
using MetroHub.Core.Search.Native;
using CommunityToolkit.Mvvm.Messaging;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Image = System.Windows.Controls.Image;
using TextBlock = System.Windows.Controls.TextBlock;

namespace MetroHub;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle manages disposable fields via OnClosed and App teardown.")]
public sealed partial class MainWindow : BorderlessFluentWindow, INotifyPropertyChanged
{
    private RunningAppTrackerService? _runningAppTracker;
    internal bool DeferRunningAppTrackerUpdates { get; set; }

    private ObservableCollection<TileModel> _tiles = new();
    public ObservableCollection<TileModel> Tiles
    {
        get => _tiles;
        set
        {
            if (_tiles != value)
            {
                if (_tiles != null)
                {
                    _tiles.CollectionChanged -= OnTilesCollectionChanged;
                }
                _tiles = value;
                if (_tiles != null)
                {
                    _tiles.CollectionChanged += OnTilesCollectionChanged;
                }
                NotifyPropertyChanged();
                if (_tiles != null && !DeferRunningAppTrackerUpdates)
                {
                    _runningAppTracker?.UpdateTiles(_tiles);
                }
            }
        }
    }

    private void OnTilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move) return;
        if (_tiles != null)
        {
            _runningAppTracker?.UpdateTiles(_tiles);
        }
    }

    private ObservableCollection<TileGroupModel> _groups = new();
    public ObservableCollection<TileGroupModel> Groups
    {
        get => _groups;
        set
        {
            if (_groups != value)
            {
                _groups = value;
                NotifyPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void NotifyPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public AppSettings Settings { get; set; } = new();
    public string HotkeyDisplayString => Settings?.HotkeyDisplayString ?? "Ctrl + `";

    public static MainWindow? Current { get; private set; }
    
    private int _dialogOpenCount;
    private static int _dialogScopeDepth;

    public bool IsDialogOpen
    {
        get => _dialogOpenCount > 0 || _dialogScopeDepth > 0;
        set
        {
            if (value)
                System.Threading.Interlocked.Increment(ref _dialogOpenCount);
            else
            {
                int current;
                do
                {
                    current = _dialogOpenCount;
                    if (current <= 0) break;
                } while (System.Threading.Interlocked.CompareExchange(ref _dialogOpenCount, current - 1, current) != current);
            }
            Dispatcher.InvokeAsync(UpdateDialogScrim).FireAndForget("MainWindow.UpdateDialogScrim");
        }
    }

    /// <summary>
    /// Smoothly animates the ambient canvas focus scrim (smoke layer) to softly dim the background
    /// canvas whenever a modal dialog or the settings window is active, providing high-contrast elevation.
    /// </summary>
    public void UpdateDialogScrim()
    {
        if (AmbientFocusScrim == null) return;

        bool shouldDim = IsDialogOpen;
        double targetOpacity = shouldDim ? 1.0 : 0.0;
        AmbientFocusScrim.IsHitTestVisible = shouldDim;

        var anim = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        anim.Completed += (s, e) =>
        {
            AmbientFocusScrim.Opacity = targetOpacity;
            AmbientFocusScrim.BeginAnimation(UIElement.OpacityProperty, null);
        };

        AmbientFocusScrim.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void OnAmbientFocusScrimMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDialogOpen && (DateTime.UtcNow - _lastShownTime).TotalMilliseconds >= 200)
        {
            e.Handled = true;
            DismissOpenDialogs();
        }
    }

    /// <summary>
    /// Universally keeps MetroHub open and suppresses auto-dismiss when an external modal,
    /// file picker, or UAC elevation prompt is active, then automatically restores foreground focus.
    /// Supports re-entrant/nested dialog scopes safely.
    /// </summary>
    public static IDisposable EnterDialogScope()
    {
        var win = Current;
        if (win == null) return ActionDisposable.Empty;

        Interlocked.Increment(ref _dialogScopeDepth);
        win.Dispatcher.InvokeAsync(win.UpdateDialogScrim).FireAndForget("MainWindow.EnterDialogScope.Scrim");

        return new ActionDisposable(() =>
        {
            if (win == null) return;
            if (Interlocked.Decrement(ref _dialogScopeDepth) <= 0)
            {
                Interlocked.Exchange(ref _dialogScopeDepth, 0);
                win._lastShownTime = DateTime.UtcNow;
                win.Dispatcher.InvokeAsync(win.UpdateDialogScrim).FireAndForget("MainWindow.ExitDialogScope.Scrim");
                win.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        win.Activate();
                        win.Focus();
                        Keyboard.Focus(win);
                    }
                    catch (Exception ex)
                    {
                        Safe.Log(ex, "MainWindow.Activate");
                    }
                }).FireAndForget("MainWindow.ExitDialogScope.Activate");
            }
        });
    }

    /// <summary>
    /// Explicitly sets the dialog state and brings MetroHub to foreground upon closing.
    /// </summary>
    public static void SetDialogOpen(bool isOpen)
    {
        var win = Current;
        if (win == null) return;

        Action action = () =>
        {
            win.IsDialogOpen = isOpen;
            win.UpdateDialogScrim();
            if (!isOpen)
            {
                try { win.Activate(); win.Focus(); Keyboard.Focus(win); } catch (Exception ex) { Safe.Log(ex, "MainWindow.Activate"); }
                if (!win.Settings.SidebarPinned && (win.AllAppsDrawer == null || !win.AllAppsDrawer.IsOpen))
                {
                    Point mousePos = Mouse.GetPosition(win);
                    bool isMouseOverRail = (win.SidebarRail != null && win.SidebarRail.IsMouseOver) || (mousePos.X >= 0 && mousePos.X <= 48);
                    if (!isMouseOverRail)
                    {
                        win.HideSidebarRail();
                    }
                }
            }
        };

        if (win.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            win.Dispatcher.InvokeAsync(action).FireAndForget("MainWindow.SetDialogOpen");
        }
    }

    private sealed class ActionDisposable : IDisposable
    {
        public static readonly ActionDisposable Empty = new(null);
        private Action? _action;
        public ActionDisposable(Action? action) => _action = action;
        public void Dispose()
        {
            var a = System.Threading.Interlocked.Exchange(ref _action, null);
            a?.Invoke();
        }
    }

    public static readonly DependencyProperty CurrentScaleProperty =
        DependencyProperty.Register(nameof(CurrentScale), typeof(double), typeof(MainWindow),
            new PropertyMetadata(1.0, OnCurrentScaleChanged));

    private static void OnCurrentScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is double scale)
        {
            GeometryTokens.ApplyUiScale(scale);
        }
    }

    public double CurrentScale
    {
        get => (double)GetValue(CurrentScaleProperty);
        set => SetValue(CurrentScaleProperty, value);
    }

    private readonly HotkeyService _hotkeyService = new();
    private bool _isClosingToExit;
    private IntPtr _previousForegroundWindow = IntPtr.Zero;

    private bool _isDismissing
    {
        get => IsDismissing;
        set => IsDismissing = value;
    }

    private IntPtr _winEventHook = IntPtr.Zero;
    private NativeMethods.WinEventDelegate? _winEventDelegate;
    private System.Threading.Timer? _keepWarmTimer;
    private uint _shellChangeNotifyId;

    public MainWindow()
    {
        Current = this;
        TileModel.WidgetViewModelFactory ??= MetroHub.Widgets.Registry.WidgetRegistry.CreateViewModelForTile;
        InitializeComponent();
        DataContext = this;


        LoadData();
        InitializeWorkspaces();

        AddHandler(TileControl.TileActivatedEvent, new RoutedEventHandler(OnTileActivated));
        AddHandler(TileControl.TileUnpinnedEvent, new RoutedEventHandler(OnTileUnpinned));
        AddHandler(TileControl.TileModifiedEvent, new RoutedEventHandler(OnTileModified));

        SetupSidebarTimers();
        MediaControlOverlay?.Attach(
            BackdropManager.MediaEngine,
            () => Settings,
            () => IsDialogOpen,
            () => MetroHub.Presentation.Dialogs.OnlineVideoDialog.Show(this));

        SidebarRail.InitializeSettings(Settings);
        SidebarRail.ShortcutsChanged += OnSidebarShortcutsChanged;
        UpdateSidebarVisibilityInitial();

        if (AllAppsDrawer != null)
        {
            AllAppsDrawer.RefreshRequested += (s, e) => TriggerBackgroundAppsCatalogRefresh();
            AllAppsDrawer.IsAppPinnedPredicate = IsCatalogItemPinned;
            AllAppsDrawer.IsFilePinnedPredicate = IsFilePathPinned;
            AllAppsDrawer.InitializeSettings(Settings);
        }

        Loaded += OnMainWindowLoaded;
        Activated += OnWindowActivated;
        RootGrid.LostMouseCapture += OnRootGridLostMouseCapture;
        LostMouseCapture += OnRootGridLostMouseCapture;
        SizeChanged += (s, e) =>
        {
            UpdateLayoutMetrics();
            UpdateCanvasHeight();
            UpdateExposedAddSlots();
            if (e.WidthChanged)
            {
                foreach (var ws in WorkspaceManager.Instance.Workspaces)
                {
                    if (ws != WorkspaceManager.Instance.ActiveWorkspace)
                    {
                        ws.IsLayoutDirty = true;
                    }
                }
            }
            if (AllAppsDrawer != null && AllAppsDrawer.IsOpen && _canvasScissorTranslate != null)
            {
                _canvasScissorTranslate.X = (AllAppsDrawer.DrawerWidth > 0 ? AllAppsDrawer.DrawerWidth : 340.0);
            }
        };

        InstalledAppsService.AppsCatalogChanged += OnAppsCatalogChanged;
        StartBackgroundMaintenance();
        InitializeKeepWarmTimer();

        PreviewTextInput += OnWindowPreviewTextInput;
        PreviewMouseDown += OnWindowPreviewMouseDown;
        ContentScrollViewer.ScrollChanged += OnContentScrollViewerScrollChanged;

        // Auto-persist layout in background when any widget notifies of settings changes (debounced to avoid UI stutter on rapid changes)
        WeakReferenceMessenger.Default.Register<MainWindow, WidgetSettingsChangedMessage>(
            this,
            (r, msg) =>
            {
                r.DebounceLayoutPersistence();
            });

        WeakReferenceMessenger.Default.Register<MainWindow, TargetLaunchFailedMessage>(
            this,
            (r, msg) =>
            {
                r.Dispatcher.InvokeAsync(() =>
                {
                    if (!r.IsVisible)
                    {
                        r.ShowScreen();
                    }
                    r.ShowToast($"Could not open {msg.Title}.", isError: true);
                }).FireAndForget("MainWindow.TargetLaunchFailedMessage");
            });

        RegisterCanvasMessageHandlers();
        InitializeCompanionService();
    }

    private void InitializeCompanionService()
    {
        var service = LocalCompanionService.Instance;
        service.WorkspacesHandler = () =>
        {
            var wm = WorkspaceManager.Instance;
            var list = new List<CompanionWorkspaceDto>(wm.Workspaces.Count);
            string activeId = wm.ActiveWorkspace?.Id ?? "default";
            foreach (var ws in wm.Workspaces)
            {
                list.Add(new CompanionWorkspaceDto(ws.Id, ws.Name, ws.Id == activeId));
            }
            return list;
        };

        service.PinTileHandler = async (req, ct) =>
        {
            return await TileManager.PinWebLinkFromCompanionAsync(req, ct);
        };

        service.PinTileGroupHandler = async (req, ct) =>
        {
            return await TileManager.PinTileGroupFromCompanionAsync(req, ct);
        };

        service.MetroSyncHandler = async (req, ct) =>
        {
            var (success, statusCode, message, sentItem) = await MetroHub.Widgets.Catalog.MetroSync.Services.MetroSyncOutboundService
                .SendFromCompanionAsync(req.Text, req.Url, req.ImageUrl, CompanionImageDownloader.DownloadImageBytesAsync, ct)
                .ConfigureAwait(false);

            if (success && sentItem != null)
            {
                WidgetMessenger.Send(new MetroSyncOutboundSentMessage(sentItem));
            }

            return new CompanionMetroSyncResult(success, statusCode, message);
        };

        if (Settings.BrowserExtensionCompanionEnabled)
        {
            service.StartAsync().FireAndForget("MainWindow.StartCompanionService");
        }
    }

    private void RegisterCanvasMessageHandlers()
    {
        WeakReferenceMessenger.Default.Register<MainWindow, QuerySelectedTilesMessage>(this, (r, m) => m.Reply(r.SelectedTiles));
        WeakReferenceMessenger.Default.Register<MainWindow, QueryGroupsMessage>(this, (r, m) => m.Reply(r.Groups));
        WeakReferenceMessenger.Default.Register<MainWindow, QuerySidebarRailMessage>(this, (r, m) => m.Reply(r.SidebarRail));

        WeakReferenceMessenger.Default.Register<MainWindow, TileClearSelectionMessage>(this, (r, m) => r.ClearTileSelection());
        WeakReferenceMessenger.Default.Register<MainWindow, TileBatchResizeMessage>(this, (r, m) => r.BatchResizeSelectedTiles(m.SpanX, m.SpanY, m.SourceTile));
        WeakReferenceMessenger.Default.Register<MainWindow, TileBatchStyleMessage>(this, (r, m) => r.BatchStyleSelectedTiles(m.Style, m.SourceTile));
        WeakReferenceMessenger.Default.Register<MainWindow, TileCreateGroupMessage>(this, (r, m) => r.CreateGroupFromSelectedTiles(m.SourceTile));
        WeakReferenceMessenger.Default.Register<MainWindow, TileAddToGroupMessage>(this, (r, m) => r.AddTilesToExistingGroup(m.Targets as IList<TileModel> ?? m.Targets.ToList(), m.TargetGroup));
        WeakReferenceMessenger.Default.Register<MainWindow, TileBatchUnpinMessage>(this, (r, m) => r.BatchUnpinSelectedTiles(m.SourceTile));
        WeakReferenceMessenger.Default.Register<MainWindow, TileBatchDeleteMessage>(this, (r, m) => r.BatchDeletePastedAssets(m.SourceTile));
        WeakReferenceMessenger.Default.Register<MainWindow, TileToggleSidebarPinMessage>(this, (r, m) => SidebarPinningService.HandleTogglePin(r.SidebarRail, m.Tile, r.SelectedTiles));
        WeakReferenceMessenger.Default.Register<MainWindow, ShowModalDialogRequestMessage>(this, (r, m) => r.ShowModalDialog(m.ShowDialogAction));

        WeakReferenceMessenger.Default.Register<MainWindow, GroupFlashLockedMessage>(this, (r, m) => r.FlashLockedGroupPerimeter(m.Group));
        WeakReferenceMessenger.Default.Register<MainWindow, GroupRenameMessage>(this, (r, m) =>
        {
            r.RenameGroup(m.Group, m.NewTitle);
            m.Reply(true);
        });
        WeakReferenceMessenger.Default.Register<MainWindow, GroupStartDragMessage>(this, (r, m) => r.StartGroupDrag(m.Group, m.MouseArgs));
        WeakReferenceMessenger.Default.Register<MainWindow, GroupToggleLockMessage>(this, (r, m) =>
        {
            r.ToggleGroupLock(m.Group);
            m.Reply(true);
        });
        WeakReferenceMessenger.Default.Register<MainWindow, GroupSetColorMessage>(this, (r, m) =>
        {
            if (m.HexColor != null) r.SetGroupColor(m.Group, m.HexColor);
        });
        WeakReferenceMessenger.Default.Register<MainWindow, GroupSetTintColorMessage>(this, (r, m) => r.SetGroupTintColor(m.Group, m.HexTint));
        WeakReferenceMessenger.Default.Register<MainWindow, GroupUngroupMessage>(this, (r, m) => r.UngroupTiles(m.Group));
        WeakReferenceMessenger.Default.Register<MainWindow, GroupDeleteMessage>(this, (r, m) => r.DeleteGroupAndTiles(m.Group));
        WeakReferenceMessenger.Default.Register<MainWindow, GroupLaunchTilesMessage>(this, (r, m) => r.LaunchGroupTiles(m.Group));
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            var textInput = (focused as System.Windows.Controls.Primitives.TextBoxBase)
                         ?? (DependencyObject?)(focused as System.Windows.Controls.PasswordBox)
                         ?? FindParent<System.Windows.Controls.Primitives.TextBoxBase>(focused)
                         ?? (DependencyObject?)FindParent<System.Windows.Controls.PasswordBox>(focused);

            if (textInput != null)
            {
                var clicked = e.OriginalSource as DependencyObject;
                if (clicked == null || !IsDescendantOf(clicked, textInput))
                {
                    // If the user clicked inside the same widget card, allow that widget to manage its own focus.
                    var parentCard = FindParent<MetroHub.Widgets.WidgetCard>(textInput);
                    if (clicked != null && parentCard != null && IsDescendantOf(clicked, parentCard))
                    {
                        return;
                    }

                    Focus();
                    Keyboard.Focus(this);
                    FocusManager.SetFocusedElement(this, this);
                }
            }
        }
    }

    private static DependencyObject? GetVisualOrLogicalParent(DependencyObject? node)
    {
        if (node == null) return null;

        if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
        {
            var parent = VisualTreeHelper.GetParent(node);
            if (parent != null) return parent;
        }

        if (node is FrameworkElement fe)
        {
            return fe.Parent ?? fe.TemplatedParent ?? LogicalTreeHelper.GetParent(node);
        }

        if (node is FrameworkContentElement fce)
        {
            return fce.Parent ?? fce.TemplatedParent ?? LogicalTreeHelper.GetParent(node);
        }

        return LogicalTreeHelper.GetParent(node);
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject root)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, root))
            {
                return true;
            }

            if (node is System.Windows.Controls.Primitives.Popup popup)
            {
                node = popup.PlacementTarget ?? popup.Parent;
                continue;
            }

            node = GetVisualOrLogicalParent(node);
        }

        return false;
    }

    private void OnRootGridLostMouseCapture(object sender, MouseEventArgs e)
    {
        // LostMouseCapture bubbles, so losing capture on a control INSIDE a tile also lands
        // here. That happens normally on every widget that opts into Tag="AllowTileDrag":
        // ButtonBase captures the mouse on press, then the hub takes capture away from it when
        // the press is promoted to a drag. Reacting to that would cancel the drag the hub just
        // started, so only the hub's own capture holders may trigger cleanup.
        if (e.OriginalSource is DependencyObject source
            && !ReferenceEquals(source, RootGrid)
            && !ReferenceEquals(source, this)
            && FindParent<Presentation.Controls.TileControl>(source) != null)
        {
            return;
        }

        if (_isDragging || _isPotentialDrag || _isRubberBanding)
        {
            CancelActiveDrag();
        }
    }

    private DateTime _lastShownTime = DateTime.MinValue;
    private int _showSequence;
    private bool _isFullyActivated;
    internal bool _isPeekActive;

    private void EnsureTopmost(bool topmost)
    {
        if (Dispatcher.CheckAccess())
        {
            if (Topmost != topmost) Topmost = topmost;
        }
        else
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (Topmost != topmost) Topmost = topmost;
            }).FireAndForget("MainWindow.EnsureTopmost");
        }
    }

    internal static bool ShouldHandlePeekOverlay(IntPtr foreHwnd, uint foreProcessId)
    {
        return PowerToysPeekLauncher.IsPeekWindow(foreHwnd, foreProcessId) ||
            (PowerToysPeekLauncher.IsRecentLaunch && (foreHwnd == IntPtr.Zero || PowerToysPeekLauncher.IsPowerToysProcess(foreProcessId)));
    }

    internal bool HandlePeekOverlay(IntPtr foreHwnd, uint foreProcessId)
    {
        if (ShouldHandlePeekOverlay(foreHwnd, foreProcessId))
        {
            _isPeekActive = true;
            if (foreHwnd != IntPtr.Zero && PowerToysPeekLauncher.IsPeekWindow(foreHwnd, foreProcessId))
            {
                NativeMethods.SetWindowPos(
                    foreHwnd,
                    NativeMethods.HWND_TOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            if (foreHwnd != IntPtr.Zero)
            {
                EnsureTopmost(false);
            }
            return true;
        }

        return false;
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        _runningAppTracker = new RunningAppTrackerService();
        _runningAppTracker.Initialize(Tiles);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _isFullyActivated = true;
        if (_isPeekActive || !Topmost)
        {
            _isPeekActive = false;
            if (!Topmost && IsVisible && !_isDismissing)
            {
                EnsureTopmost(true);
            }
        }

        if ((_isDragging || _isPotentialDrag || _isRubberBanding) && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            CancelActiveDrag();
        }

        if (AllAppsDrawer == null || !AllAppsDrawer.IsOpen)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (AllAppsDrawer == null || !AllAppsDrawer.IsOpen)
                {
                    // Give the window real keyboard focus so WPF routes PreviewTextInput
                    // through the window — without this, Keyboard.FocusedElement stays null
                    // and typing never reaches OnWindowPreviewTextInput on first launch.
                    Focus();
                    Keyboard.Focus(this);
                }
            }, DispatcherPriority.Input).FireAndForget("MainWindow.OnWindowActivated.Focus");
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isDragging || _isPotentialDrag || _isRubberBanding)
        {
            CancelActiveDrag();
        }

        // Must be fully activated first, and ignore premature deactivation within 150ms of opening
        if (!_isFullyActivated)
        {
            return;
        }

        if ((DateTime.UtcNow - _lastShownTime).TotalMilliseconds < 150)
        {
            return;
        }

        if (!ShouldDismissForForegroundWindow(NativeMethods.GetForegroundWindow()))
        {
            return;
        }

        if (IsVisible && !_isDismissing && Settings.DismissOnDeactivate)
        {
            DismissOpenDialogs();
            HideScreen(restorePreviousFocus: false);
        }
    }

    private bool ShouldDismissForForegroundWindow(IntPtr foreHwnd)
    {
        // Transient null/invalid foreground handles during owned-window Hide() or modal ShowDialog()
        // must never dismiss MetroHub.
        if (foreHwnd == IntPtr.Zero)
        {
            return false;
        }

        uint currentProcessId = (uint)Environment.ProcessId;
        _ = NativeMethods.GetWindowThreadProcessId(foreHwnd, out uint foreProcessId);
        if (foreProcessId == 0 || foreProcessId == currentProcessId)
        {
            return false;
        }

        if (HandlePeekOverlay(foreHwnd, foreProcessId))
        {
            return false;
        }

        if (IsTransientToolOverlay(foreHwnd, foreProcessId))
        {
            return false;
        }

        return true;
    }

    private void LoadData()
    {
        Settings = SettingsService.Instance.Current;
        GeometryTokens.ApplyCornerRadius(Settings.TileCornerRadius);
        WorkspaceManager.Instance.Initialize();
        var activeWs = WorkspaceManager.Instance.ActiveWorkspace;
        Tiles = activeWs.Tiles;
        Groups = activeWs.Groups;
        GridPlacementService.SetActiveGroups(Groups);

        // Auto-migrate: ensure Row 0 is the dedicated header zone.
        // Shift loose tiles that start at Row 0 down to Row >= 1, preserving relative spacing.
        var looseTilesAtZero = Tiles.Where(t => string.IsNullOrEmpty(t.Group) && t.Row == 0).ToList();
        if (looseTilesAtZero.Count > 0)
        {
            foreach (var t in Tiles.Where(t => string.IsNullOrEmpty(t.Group)))
            {
                t.Row += 1;
            }
            StorageService.SaveWorkspaceLayout(activeWs.Id, Tiles);
        }

        // Re-sync all tiles pixel positions with current GridPlacementService metrics
        foreach (var t in Tiles)
        {
            t.Col = Math.Max(0, t.Col);
            t.Row = Math.Max(1, t.Row);
            t.X = GridPlacementService.PixelXFromCol(t.Col);
        }

        // Housekeeping: widget state files are keyed by tile id, so files whose tile no longer
        // exists are dead weight. Pruned across ALL workspaces so inactive workspace widgets are safe.
        var allWorkspaceTileIds = WorkspaceManager.Instance.GetAllTileIdsAcrossAllWorkspaces();
        WidgetStateStore.Default.PruneAllExcept(allWorkspaceTileIds);

        DiscoverGroupsFromTiles();
        EnsureGroupIndices();
        MigrateGroupColumnOffsets();
        CompactGroupGaps();
        UpdateLayoutMetrics();
        UpdateGroupHeaderPositions();

        var canvas = GetOrCreateCanvas(activeWs);
        canvas.Visibility = Visibility.Visible;
        _activeCanvas = canvas;
        UpdateCanvasHeight();
        UpdateExposedAddSlots();
        activeWs.IsLayoutDirty = false;

        if (activeWs.ScrollOffset > 0 && ContentScrollViewer != null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (ContentScrollViewer != null)
                {
                    ContentScrollViewer.UpdateLayout();
                    SmoothPhysicsScrollBehavior.ResetOffset(ContentScrollViewer, activeWs.ScrollOffset);
                }
            }).FireAndForget("MainWindow.RestoreScrollOffset");
        }
    }

    private void OnSourceInitialized(object sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        SnapToWorkArea();
        if (BackdropManager.IsOnlineVideoBackdrop(Settings.BackdropType))
        {
            BackdropManager.PrepareDeferredOnlineVideoBackdrop();
            ContentRendered -= OnInitialContentRenderedForOnlineVideo;
            ContentRendered += OnInitialContentRenderedForOnlineVideo;
        }
        else
        {
            ApplyConfiguredBackdrop();
        }

        var hwndSource = HwndSource.FromHwnd(hwnd);
        hwndSource?.AddHook(WndProc);
        ClipboardSource.Instance?.AttachHwnd(hwnd);

        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _hotkeyService.Register(hwnd, Settings);

        _winEventDelegate = OnSystemForegroundChanged;
        _winEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);

        try
        {
            var entry = new NativeMethods.SHChangeNotifyEntry { pIdl = IntPtr.Zero, fRecursive = true };
            _shellChangeNotifyId = NativeMethods.SHChangeNotifyRegister(
                hwnd,
                NativeMethods.SHCNF_ACCEPT_INTERRUPTS | NativeMethods.SHCNF_ACCEPT_NON_INTERRUPTS,
                NativeMethods.SHCNE_ASSOCCHANGED,
                (uint)NativeMethods.WM_SHNOTIFY,
                1,
                ref entry);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MainWindow.SHChangeNotifyRegister");
        }
    }

    private void OnInitialContentRenderedForOnlineVideo(object? sender, EventArgs e)
    {
        ContentRendered -= OnInitialContentRenderedForOnlineVideo;
        if (BackdropManager.IsOnlineVideoBackdrop(Settings.BackdropType))
        {
            ApplyConfiguredBackdrop(force: true);
        }
    }

    private void OnSystemForegroundChanged(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!IsVisible || _isDismissing) return;

        // Prevent premature dismissal in first 150ms of opening
        if ((DateTime.UtcNow - _lastShownTime).TotalMilliseconds < 150) return;

        // If user is currently dragging a tile, don't dismiss
        if (_isDragging || _isPotentialDrag || _isRubberBanding) return;

        // Check if the foreground window belongs to an external process (taskbar, clock, other app, desktop)
        uint currentProcessId = (uint)Environment.ProcessId;
        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint foreProcessId);

        if (foreProcessId != 0 && foreProcessId != currentProcessId)
        {
            // If the incoming window is PowerToys Peek, keep MetroHub visible and floating underneath
            if (HandlePeekOverlay(hwnd, foreProcessId))
            {
                return;
            }

            // If the incoming window is a transient tool window or screen capture overlay (Snipping Tool, crosshairs, etc.), do not dismiss
            if (IsTransientToolOverlay(hwnd, foreProcessId))
            {
                return;
            }

            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || _isDismissing || !Settings.DismissOnDeactivate) return;

                // Re-check live foreground window on the UI thread so stale switch events
                // during owned-window hide or modal dialog open never dismiss MetroHub.
                if (!ShouldDismissForForegroundWindow(NativeMethods.GetForegroundWindow())) return;

                DismissOpenDialogs();
                HideScreen(restorePreviousFocus: false);
            }).FireAndForget("MainWindow.DismissOnDeactivate");
        }
    }

    /// <summary>
    /// Identifies whether a window belongs to the Windows shell surface (Taskbar, Desktop, Start Menu, System Tray, Action Center)
    /// where activation indicates the user intentionally clicked outside or navigated away from MetroHub.
    /// </summary>
    private static bool IsShellSurface(IntPtr hwnd, uint processId)
    {
        if (hwnd == IntPtr.Zero) return false;

        // 1. Direct Shell Window handles (Desktop / Program Manager)
        if (hwnd == NativeMethods.GetShellWindow() || hwnd == NativeMethods.GetDesktopWindow())
        {
            return true;
        }

        // 2. Standard Windows Shell Class Names (Taskbar, Multi-Monitor Taskbars, Desktop Workers, Tray Overflow)
        string className = NativeMethods.GetWindowClassName(hwnd);
        if (!string.IsNullOrEmpty(className))
        {
            if (className == "Shell_TrayWnd" ||
                className == "Shell_SecondaryTrayWnd" ||
                className == "Progman" ||
                className == "WorkerW" ||
                className == "NotifyIconOverflowWindow")
            {
                return true;
            }
        }

        // 3. Known Windows Shell processes (Explorer, Start Menu, Windows Search, Action Center)
        if (processId != 0)
        {
            try
            {
                using var proc = Process.GetProcessById((int)processId);
                string procName = proc.ProcessName;
                if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                // Process may have exited or access denied
                Safe.Ignore(ex, "MainWindow.IsShellSurface.ProcessLookup");
            }
        }

        return false;
    }

    /// <summary>
    /// Identifies whether a window is a transient tool window, screen capture overlay, or HUD
    /// (e.g. Snipping Tool, ShareX, Greenshot, Game Bar, PowerToys Color Picker, Radeon/GeForce HUD),
    /// rather than a true application or shell surface that the user switched to.
    /// Uses standard Win32 extended window styles (WS_EX_TOOLWINDOW, WS_EX_TRANSPARENT, WS_EX_NOACTIVATE),
    /// while strictly excluding Windows Shell surfaces (Taskbar, Desktop, Start Menu, System Tray).
    /// </summary>
    internal static bool IsTransientToolOverlay(IntPtr hwnd, uint processId)
    {
        if (hwnd == IntPtr.Zero) return false;

        // Windows Shell surfaces (Taskbar, Desktop, Start Menu, System Tray) must NEVER be treated as transient overlays.
        // Interacting with them means the user clicked outside or navigated away.
        if (IsShellSurface(hwnd, processId))
        {
            return false;
        }

        // PowerToys Peek preview window is a transient preview tool that floats over MetroHub
        if (PowerToysPeekLauncher.IsPeekWindow(hwnd, processId))
        {
            return true;
        }

        try
        {
            int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            if (exStyle == 0) return false;

            // 1. WS_EX_TOOLWINDOW (0x80): Floating palette/tool window excluded from Alt+Tab and taskbar
            // (Snipping Tool overlay, crosshairs, color pickers, HUD overlays).
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            {
                return true;
            }

            // 2. WS_EX_TRANSPARENT (0x20) or WS_EX_NOACTIVATE (0x08000000): Transient click-through or non-activating HUD layer.
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_NOACTIVATE = 0x08000000;
            if ((exStyle & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0)
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MainWindow.IsTransientToolOverlay");
        }

        return false;
    }

    private void DismissOpenDialogs(bool force = false)
    {
        if (Application.Current == null) return;
        var openWindows = Application.Current.Windows.OfType<Window>().ToList();
        foreach (Window window in openWindows)
        {
            if (window is MetroHub.Presentation.Dialogs.MetroDialog dialog)
            {
                if (force || dialog.DismissOnDeactivate)
                {
                    dialog.DismissDialog();
                }
            }
            else if (window is MetroHub.Presentation.Views.Settings.SettingsWindow settingsWin)
            {
                settingsWin.Dismiss();
            }
            else if (window != this)
            {
                try { window.Close(); } catch (Exception ex) { Safe.Ignore(ex, "MainWindow.DismissOpenDialogs.Close"); }
            }
        }
    }

    public void PlayOpenAnimation()
    {
        _isDismissing = false;

        if (RootGrid != null)
        {
            RootGrid.IsHitTestVisible = true;
        }
    }

    public void DismissWithAnimation()
    {
        if (!IsVisible) return;

        if (_isDragging || _isPotentialDrag || _isRubberBanding)
        {
            CancelActiveDrag();
        }

        Hide();
        ReleaseWorkspaceCachesOnHide();
        _isDismissing = false;
        _isFullyActivated = false;
        _isPeekActive = false;
        Topmost = false;

        if (RootGrid != null) RootGrid.IsHitTestVisible = true;
    }

    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_GETOBJECT = 0x003D;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_DPICHANGED = 0x02E0;
    private const int SPI_SETWORKAREA = 0x002F;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETOBJECT)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == NativeMethods.WM_SHOW_METROHUB)
        {
            Dispatcher.Invoke(ShowScreen);
            handled = true;
        }
        else if (msg == NativeMethodsSearch.WM_CLIPBOARDUPDATE)
        {
            ClipboardSource.Instance?.OnClipboardUpdate();
            handled = true;
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    _cachedWorkArea = Rect.Empty;
                    _cachedDpiX = 0;
                    _cachedDpiY = 0;
                    if (IsVisible)
                    {
                        SnapToWorkArea(force: true);
                        ApplyConfiguredBackdrop(force: true);
                        await Task.Delay(200);
                        SnapToWorkArea(force: true);
                    }
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "MainWindow.WndProc.WM_DISPLAYCHANGE");
                }
            }).FireAndForget("MainWindow.WndProc.WM_DISPLAYCHANGE");
        }
        else if (msg == WM_DPICHANGED)
        {
            _cachedWorkArea = Rect.Empty;
            _cachedDpiX = 0;
            _cachedDpiY = 0;
            // Do not set handled = true! Allow WPF HwndSource to process WM_DPICHANGED,
            // update internal transform matrices, and invoke OnDpiChanged.
            handled = false;
        }
        else if (msg == NativeMethods.WM_SHNOTIFY || msg == WM_SETTINGCHANGE)
        {
            if (msg == WM_SETTINGCHANGE && (wParam.ToInt32() == SPI_SETWORKAREA || lParam == IntPtr.Zero))
            {
                _cachedWorkArea = Rect.Empty;
                SnapToWorkArea(force: true);
            }
            IconExtractorService.InvalidateAssociationCache();
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (msg == WM_SETTINGCHANGE)
                    {
                        ApplyConfiguredBackdrop();
                        await Task.Delay(400);
                        ApplyConfiguredBackdrop();
                    }

                    // Refresh active document tile icons if default Windows app association changed
                    if (Tiles != null)
                    {
                        foreach (var tile in Tiles)
                        {
                            if (tile.TileType != TileType.Widget &&
                                !string.IsNullOrWhiteSpace(tile.TargetPath) &&
                                !IconExtractorService.IsImageFile(tile.TargetPath))
                            {
                                string ext = Path.GetExtension(tile.TargetPath);
                                if (!string.IsNullOrEmpty(ext) &&
                                    !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                                    !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                                    !ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) &&
                                    !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                                {
                                    string? newIcon = IconExtractorService.ExtractAndCacheIcon(tile.TargetPath);
                                    if (!string.IsNullOrWhiteSpace(newIcon) && tile.IconPath != newIcon)
                                    {
                                        tile.IconPath = newIcon;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "MainWindow.WndProc.WM_SETTINGCHANGE");
                }
            }).FireAndForget("MainWindow.WndProc.WM_SETTINGCHANGE");
        }

        return IntPtr.Zero;
    }

    private Rect _cachedWorkArea = Rect.Empty;
    private double _cachedDpiX;
    private double _cachedDpiY;

    public void SnapToWorkArea(bool force = false)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // 1. Get raw monitor work area in physical pixels anchored to window
        Rect workAreaPixels = NativeMethods.GetActiveMonitorWorkArea(hwnd, _previousForegroundWindow);

        // 2. Query active monitor DPI scaling factor for this window
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        // If bounds and DPI have not changed, skip redundant layout invalidations and Win32 frame resets
        if (!force &&
            _cachedWorkArea == workAreaPixels &&
            Math.Abs(_cachedDpiX - dpiX) < 0.001 &&
            Math.Abs(_cachedDpiY - dpiY) < 0.001)
        {
            return;
        }

        _cachedWorkArea = workAreaPixels;
        _cachedDpiX = dpiX;
        _cachedDpiY = dpiY;

        // 3. Convert physical pixels to WPF Device-Independent Units (DIPs)
        Left = workAreaPixels.Left / dpiX;
        Top = workAreaPixels.Top / dpiY;
        Width = workAreaPixels.Width / dpiX;
        Height = workAreaPixels.Height / dpiY;

        // 4. Force Win32 window bounds in physical pixels so the OS shell aligns exactly
        // NOTE: Dropped SWP_FRAMECHANGED to prevent WM_NCCALCSIZE frame buffer destruction
        NativeMethods.SetWindowPos(
            hwnd, 
            IntPtr.Zero,
            (int)workAreaPixels.Left, 
            (int)workAreaPixels.Top,
            (int)workAreaPixels.Width, 
            (int)workAreaPixels.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

        UpdateLayoutMetrics();
        UpdateCanvasHeight();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedWorkArea = Rect.Empty;
        _cachedDpiX = 0;
        _cachedDpiY = 0;
        SnapToWorkArea(force: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        MediaControlOverlay?.Dispose();
        CancelWorkspaceTransition();
        _runningAppTracker?.Dispose();
        _runningAppTracker = null;
        _keepWarmTimer?.Dispose();
        _keepWarmTimer = null;
        CancelPendingWallpaperLoad();
        TeardownWallpaperVideo();
        _backdropManager?.Dispose();
        ClipboardSource.Instance?.Dispose();
        LocalCompanionService.Instance.StopAsync().FireAndForget("MainWindow.StopCompanionService");
        DismissOpenDialogs(force: true);
        base.OnClosed(e);
    }

    private void InitializeKeepWarmTimer()
    {
        // Gentle 10-minute idle pulse to keep the 40-50 MB core WPF/.NET runtime resident in physical RAM
        _keepWarmTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!IsVisible)
                    {
                        // Microscopic read to touch the framework page tables without doing heavy work
                        _ = this.IsLoaded;
                    }
                }), DispatcherPriority.SystemIdle).FireAndForget("MainWindow.KeepWarm");
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "MainWindow.KeepWarm");
            }
        }, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
    }

    private void OnHotkeyPressed()
    {
        Dispatcher.Invoke(ToggleVisibility);
    }

    public void ToggleVisibility()
    {
        if (IsVisible && !_isDismissing)
        {
            HideScreen(restorePreviousFocus: true);
        }
        else
        {
            ShowScreen();
        }
    }

    public void ShowScreen()
    {
        if (_isDragging || _isPotentialDrag || _isRubberBanding)
        {
            CancelActiveDrag();
        }

        // Capture previous active foreground window BEFORE MetroHub takes focus (resolving to root owner for Electron/Chromium apps)
        IntPtr foreHwnd = NativeMethods.GetForegroundWindow();
        if (foreHwnd != IntPtr.Zero)
        {
            IntPtr root = NativeMethods.GetAncestor(foreHwnd, NativeMethods.GA_ROOTOWNER);
            if (root != IntPtr.Zero) foreHwnd = root;
        }

        IntPtr myHwnd = new WindowInteropHelper(this).Handle;
        if (foreHwnd != IntPtr.Zero && foreHwnd != myHwnd)
        {
            _ = NativeMethods.GetWindowThreadProcessId(foreHwnd, out uint forePid);
            if (forePid != (uint)Environment.ProcessId)
            {
                _previousForegroundWindow = foreHwnd;
            }
        }

        _isDismissing = false;
        _lastShownTime = DateTime.UtcNow;
        _isFullyActivated = false;
        _isPeekActive = false;

        if (AmbientFocusScrim != null)
        {
            AmbientFocusScrim.BeginAnimation(UIElement.OpacityProperty, null);
            AmbientFocusScrim.Opacity = 0.0;
        }

        SnapToWorkArea(force: true);
        ApplyBorderlessAttributes();
        ApplyConfiguredBackdrop(force: false);

        Show();
        WindowState = WindowState.Normal;
        BackdropManager.RefreshSystemBackdropIfNeeded();
        Topmost = true;
        ReinstallWinEventHook();

        // Resume video wallpaper playback if active
        BackdropManager.ResumeVideo();

        if (myHwnd != IntPtr.Zero)
        {
            NativeMethods.ForceForeground(myHwnd);
        }

        Activate();
        Focus();
        Keyboard.Focus(this);
        UpdateExposedAddSlots();

        var activeModal = Application.Current?.Windows.OfType<MetroHub.Presentation.Dialogs.MetroDialog>()
            .FirstOrDefault(d => !d.DismissOnDeactivate && d.IsLoaded && !d.IsDismissing);
        if (activeModal != null)
        {
            activeModal.Activate();
            activeModal.Focus();
        }

        // Immediate cohesive entrance animation without artificial Render-delay gating
        PlayOpenAnimation();

        // Stagger widget wake-up and background service resumption so window restore and initial scroll do not compete with 14 widgets resuming simultaneously
        int showToken = ++_showSequence;
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(120).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isDismissing || !IsVisible || _showSequence != showToken) return;

                MetroHub.Widgets.Messaging.WidgetMessenger.Send(new MetroHub.Widgets.Messaging.HubVisibilityChangedMessage(true));
                WidgetHeartbeatService.SetHubVisibility(true);
            }, DispatcherPriority.Background);

            await Task.Delay(180).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isDismissing || !IsVisible || _showSequence != showToken) return;

                InstalledAppsService.ResumeWatchers();
            }, DispatcherPriority.Background);
        }).FireAndForget("MainWindow.StaggerWidgetWakeup");

        MetroHub.Core.Services.HubState.SetVisibility(true);
    }

    public void HideScreen(bool restorePreviousFocus = true)
    {
        if (_isDismissing || !IsVisible) return;
        ++_showSequence;
        DismissOpenDialogs();
        _isDismissing = true;
        _isPeekActive = false;

        if (restorePreviousFocus && _previousForegroundWindow != IntPtr.Zero)
        {
            IntPtr targetHwnd = _previousForegroundWindow;
            _previousForegroundWindow = IntPtr.Zero;
            if (NativeMethods.IsWindow(targetHwnd))
            {
                NativeMethods.SetForegroundWindow(targetHwnd);
            }
        }
        else
        {
            _previousForegroundWindow = IntPtr.Zero;
        }

        MetroHub.Core.Services.HubState.SetVisibility(false);
        Interlocked.Exchange(ref _dialogScopeDepth, 0);
        Interlocked.Exchange(ref _dialogOpenCount, 0);
        if (AmbientFocusScrim != null)
        {
            AmbientFocusScrim.BeginAnimation(UIElement.OpacityProperty, null);
            AmbientFocusScrim.Opacity = 0.0;
        }
        if (AllAppsDrawer != null && AllAppsDrawer.IsOpen)
        {
            AllAppsDrawer.Close();
            SidebarRail?.SetAppsDrawerActive(false);
            if (MainContentAreaGrid != null)
            {
                MainContentAreaGrid.Clip = null;
                MainContentAreaGrid.BeginAnimation(UIElement.OpacityProperty, null);
                MainContentAreaGrid.Opacity = 1.0;
            }
            if (ContentScrollViewer != null) ContentScrollViewer.Clip = null;
        }
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, this);
        MetroHub.Widgets.Messaging.WidgetMessenger.Send(new MetroHub.Widgets.Messaging.HubVisibilityChangedMessage(false));
        WidgetHeartbeatService.SetHubVisibility(false);
        FlushWidgetSettingsPersistence();
        if (WorkspaceManager.Instance.ActiveWorkspace is { } activeWs && ContentScrollViewer != null)
        {
            activeWs.ScrollOffset = ContentScrollViewer.VerticalOffset;
        }
        Safe.Try(() => SaveGroupsAndLayout(immediate: true), "MainWindow.HideScreen.SaveGroupsAndLayout");
        if (!Settings.SidebarPinned)
        {
            HideSidebarRail(immediate: true);
        }
        MediaControlOverlay?.Hide(immediate: true);

        // Halt background services that are pointless when hidden
        InstalledAppsService.PauseWatchers();
        UninstallWinEventHook();

        // Auto-pause video wallpaper when hidden to ensure 0.0% CPU and 0.0% GPU decode
        _backdropManager?.PauseVideo();

        // Dismiss immediately without UI freeze (GC cleanup is deferred to ApplicationIdle in DismissWithAnimation)
        DismissWithAnimation();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool isShift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        if (isCtrl && (e.Key == Key.Z || e.Key == Key.Y))
        {
            if (IsTextInputFocused()) return;

            if (e.Key == Key.Z)
            {
                if (isShift) ExecuteRedo();
                else ExecuteUndo();
            }
            else if (e.Key == Key.Y)
            {
                ExecuteRedo();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete)
        {
            if (IsTextInputFocused()) return;

            if (Tiles.Any(t => t.IsSelected))
            {
                DeleteSelectedTiles();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.F1 && Keyboard.Modifiers == ModifierKeys.None && !IsDialogOpen && AllAppsDrawer is { IsOpen: true })
        {
            if (!e.IsRepeat)
            {
                AllAppsDrawer.OpenCommandGuide();
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None && !IsDialogOpen && AllAppsDrawer is { IsOpen: true })
        {
            if (!e.IsRepeat)
            {
                AllAppsDrawer.TriggerRefresh();
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (AllAppsDrawer != null && AllAppsDrawer.IsOpen)
            {
                AllAppsDrawer.Close();
                SidebarRail?.SetAppsDrawerActive(false);
                e.Handled = true;
                return;
            }

            if (_isDragging || _isPotentialDrag || _isRubberBanding)
            {
                CancelActiveDrag();
                e.Handled = true;
                return;
            }

            if (Tiles.Any(t => t.IsSelected))
            {
                ClearTileSelection();
                e.Handled = true;
                return;
            }

            HideScreen(restorePreviousFocus: true);
            e.Handled = true;
            return;
        }

        if (isCtrl && e.Key == Key.V)
        {
            if (IsTextInputFocused() || IsDialogOpen || _isDragging || _isPotentialDrag || _isRubberBanding)
            {
                return;
            }

            e.Handled = true;
            ExecuteCanvasPasteAsync().FireAndForget("MainWindow.ExecuteCanvasPaste");
            return;
        }
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = GetVisualOrLogicalParent(child);
        }

        return null;
    }

    private static bool IsTextInputFocused()
    {
        var focused = Keyboard.FocusedElement as DependencyObject;
        if (focused == null) return false;
        if (focused is System.Windows.Controls.Primitives.TextBoxBase || focused is System.Windows.Controls.PasswordBox)
            return true;
        if (focused is System.Windows.Controls.ComboBox cb && cb.IsEditable)
            return true;
        return FindParent<System.Windows.Controls.Primitives.TextBoxBase>(focused) != null
               || FindParent<System.Windows.Controls.PasswordBox>(focused) != null
               || FindParent<System.Windows.Controls.ComboBox>(focused)?.IsEditable == true;
    }

    private void OnCloseToTrayClick(object sender, RoutedEventArgs e)
    {
        HideScreen(restorePreviousFocus: true);
    }

    private void OnWindowPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        // Don't trigger if a dialog is open, or during active drag / rubberbanding
        if (IsDialogOpen || _isDragging || _isPotentialDrag || _isRubberBanding)
        {
            return;
        }

        // Don't trigger if modifier keys (Ctrl, Alt, Win) are held down
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != ModifierKeys.None)
        {
            return;
        }

        // Don't intercept if user is already typing in an existing input element
        if (IsTextInputFocused())
        {
            return;
        }

        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        char c = e.Text[0];
        // Ignore control characters (\b, \r, \n) and standalone whitespace
        if (char.IsControl(c) || char.IsWhiteSpace(c))
        {
            return;
        }

        if (AllAppsDrawer != null)
        {
            if (!AllAppsDrawer.IsOpen)
            {
                AllAppsDrawer.StartSearch(e.Text);
                e.Handled = true;
            }
            else
            {
                AllAppsDrawer.AppendSearch(e.Text);
                e.Handled = true;
            }
        }
    }

    private DispatcherTimer? _widgetSettingsSaveTimer;

    private void DebounceLayoutPersistence()
    {
        if (_widgetSettingsSaveTimer == null)
        {
            _widgetSettingsSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _widgetSettingsSaveTimer.Tick += (s, e) =>
            {
                _widgetSettingsSaveTimer.Stop();
                FlushWidgetSettingsPersistence();
            };
        }

        _widgetSettingsSaveTimer.Stop();
        _widgetSettingsSaveTimer.Start();
    }

    private void FlushWidgetSettingsPersistence()
    {
        _widgetSettingsSaveTimer?.Stop();
        Safe.Try(() =>
        {
            var activeWs = WorkspaceManager.Instance.ActiveWorkspace;
            if (activeWs != null && ReferenceEquals(Tiles, activeWs.Tiles))
            {
                StorageService.SaveWorkspaceLayout(activeWs.Id, activeWs.Tiles);
            }
        }, "MainWindow.FlushWidgetSettingsPersistence");
    }

    private void CleanupEventSubscriptions()
    {
        FlushWidgetSettingsPersistence();
        _widgetSettingsSaveTimer = null;

        if (SidebarRail != null)
        {
            SidebarRail.ShortcutsChanged -= OnSidebarShortcutsChanged;
        }

        InstalledAppsService.AppsCatalogChanged -= OnAppsCatalogChanged;

        if (ContentScrollViewer != null)
        {
            ContentScrollViewer.ScrollChanged -= OnContentScrollViewerScrollChanged;
        }

        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        FlushWidgetSettingsPersistence();
        Safe.Try(() => SaveGroupsAndLayout(immediate: true), "MainWindow.OnClosing.SaveGroupsAndLayout");

        if (!_isClosingToExit)
        {
            e.Cancel = true;
            HideScreen(restorePreviousFocus: true);
        }
        else
        {
            if (WorkspaceManager.Instance.ActiveWorkspace is { } activeWs && ContentScrollViewer != null)
            {
                activeWs.ScrollOffset = ContentScrollViewer.VerticalOffset;
            }
            CleanupEventSubscriptions();
            Safe.Try(() => WorkspaceManager.Instance.FlushSync(), "MainWindow.OnClosing.WorkspaceFlush");
            Safe.Try(StorageService.Flush, "MainWindow.OnClosing.StorageFlush");
            Safe.Try(InstalledAppsService.Shutdown, "MainWindow.OnClosing.InstalledAppsServiceShutdown");
            UninstallWinEventHook();
            UninstallShellChangeNotify();
            _hotkeyService.Dispose();
            base.OnClosing(e);
        }
    }

    public void ExitApplication()
    {
        _isClosingToExit = true;
        FlushWidgetSettingsPersistence();
        if (WorkspaceManager.Instance.ActiveWorkspace is { } activeWs && ContentScrollViewer != null)
        {
            activeWs.ScrollOffset = ContentScrollViewer.VerticalOffset;
        }
        Safe.Try(() => SaveGroupsAndLayout(immediate: true), "MainWindow.ExitApplication.SaveGroupsAndLayout");
        Safe.Try(() => WorkspaceManager.Instance.FlushSync(), "MainWindow.ExitApplication.WorkspaceFlush");
        Safe.Try(StorageService.Flush, "MainWindow.ExitApplication.StorageFlush");

        // Cleanly dispose and tear down all active widget models (audio endpoints, media sessions, timers)
        Safe.Try(() =>
        {
            foreach (var tile in Tiles)
            {
                tile.Teardown();
            }
        }, "MainWindow.ExitApplication.TeardownTiles");

        CleanupEventSubscriptions();
        Safe.Try(InstalledAppsService.Shutdown, "MainWindow.ExitApplication.InstalledAppsServiceShutdown");
        UninstallWinEventHook();
        UninstallShellChangeNotify();
        _runningAppTracker?.Dispose();
        _runningAppTracker = null;
        _hotkeyService.Dispose();
        Close();
        Application.Current?.Shutdown();
    }

    private void UninstallShellChangeNotify()
    {
        if (_shellChangeNotifyId != 0)
        {
            try
            {
                NativeMethods.SHChangeNotifyDeregister(_shellChangeNotifyId);
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "MainWindow.UninstallShellChangeNotify");
            }
            _shellChangeNotifyId = 0;
        }
    }

    private void UninstallWinEventHook()
    {
        if (_winEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
    }

    private void ReinstallWinEventHook()
    {
        if (_winEventHook != IntPtr.Zero) return; // Already installed
        if (_winEventDelegate == null) return;

        _winEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);
    }
}