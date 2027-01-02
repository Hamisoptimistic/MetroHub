using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Controls;
using MetroHub.Presentation.Controls.Canvas;
using MetroHub.Presentation.Dialogs;

namespace MetroHub;

public sealed partial class MainWindow
{
    private WorkspaceCanvasControl? _activeCanvas;
    private readonly Dictionary<string, WorkspaceCanvasControl> _canvasPool = new(StringComparer.OrdinalIgnoreCase);

    internal ItemsControl? TilesListBox => _activeCanvas?.TilesListBox;
    internal ItemsControl? GroupsListBox => _activeCanvas?.GroupsListBox;
    internal ItemsControl? GroupTintBackplates => _activeCanvas?.GroupTintBackplates;

    private WorkspaceCanvasControl GetOrCreateCanvas(WorkspaceModel ws)
    {
        if (_canvasPool.TryGetValue(ws.Id, out var existing))
        {
            return existing;
        }

        var canvas = new WorkspaceCanvasControl
        {
            DataContext = ws,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Top
        };

        EnsureCanvasNaturalHeight(canvas, ws);
        _canvasPool[ws.Id] = canvas;
        CanvasHostPanel?.Children.Add(canvas);
        return canvas;
    }

    private void CleanupWorkspaceCanvas(string workspaceId)
    {
        if (_canvasPool.Remove(workspaceId, out var canvas))
        {
            if (_transitionOutgoingCanvas == canvas) _transitionOutgoingCanvas = null;
            if (_transitionTargetCanvas == canvas) _transitionTargetCanvas = null;
            CanvasHostPanel?.Children.Remove(canvas);
            canvas.DataContext = null;
        }
    }

    private const double ParkedCanvasOffsetX = 100000.0;
    private const double TransitionExitOffsetDip = 64.0;
    private const double TransitionEnterOffsetDip = 168.0;
    private const double TransitionPrimeOpacity = 0.004;

    private double _baseScrollOffset;
    private bool _isTransitionAnimating;
    private bool _isPrimingTransition;
    private int _transitionAnimGen;
    private double _transitionDirection = 1.0;
    private WorkspaceCanvasControl? _transitionOutgoingCanvas;
    private WorkspaceCanvasControl? _transitionTargetCanvas;
    private WorkspaceModel? _transitionTargetModel;
    private WorkspaceModel? _lastOutgoingWorkspace;
    private CancellationTokenSource? _transitionTeardownCts;
    private CancellationTokenSource? _idlePrewarmCts;
    private EventHandler? _primeRenderHandler;

    private static readonly QuadraticEase TransitionExitEasing = CreateExitEasing();
    private static readonly CubicEase TransitionEnterEasing = CreateEnterEasing();
    private static readonly QuadraticEase TransitionEnterFadeEasing = CreateEnterFadeEasing();

    private static QuadraticEase CreateExitEasing()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        ease.Freeze();
        return ease;
    }

    private static CubicEase CreateEnterEasing()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static QuadraticEase CreateEnterFadeEasing()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static TranslateTransform PrepareCanvasForEntry(WorkspaceCanvasControl canvas, double x, double y, double opacity = 1.0)
    {
        canvas.BeginAnimation(UIElement.OpacityProperty, null);
        canvas.Opacity = opacity;

        if (canvas.RenderTransform is TranslateTransform existing)
        {
            existing.BeginAnimation(TranslateTransform.XProperty, null);
            existing.X = x;
            existing.Y = y;
            return existing;
        }

        var transform = new TranslateTransform(x, y);
        canvas.RenderTransform = transform;
        return transform;
    }

    private static void ParkCanvas(WorkspaceCanvasControl canvas)
    {
        KeyboardNavigation.SetTabNavigation(canvas, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(canvas, KeyboardNavigationMode.None);
        if (canvas.CacheMode != null)
        {
            canvas.CacheMode = null;
        }
        PrepareCanvasForEntry(canvas, ParkedCanvasOffsetX, 0.0);
        // Visibility.Hidden preserves measured/arranged bounds without GPU rendering or offscreen widget IsVisible churn.
        canvas.Visibility = Visibility.Hidden;
    }

    private static void ActivateCanvasVisual(WorkspaceCanvasControl canvas)
    {
        KeyboardNavigation.SetTabNavigation(canvas, KeyboardNavigationMode.Continue);
        KeyboardNavigation.SetDirectionalNavigation(canvas, KeyboardNavigationMode.Continue);
    }

    private void EnsureCanvasNaturalHeight(WorkspaceCanvasControl canvas, WorkspaceModel ws)
    {
        double viewportHeight = ContentScrollViewer?.ActualHeight > 0 ? ContentScrollViewer.ActualHeight : 600.0;
        double naturalHeight = Math.Max(viewportHeight, CalculateWorkspaceMaxBottom(ws));
        if (double.IsNaN(canvas.Height) || Math.Abs(canvas.Height - naturalHeight) > 0.5)
        {
            canvas.Height = naturalHeight;
        }
    }

    private static double CalculateWorkspaceMaxBottom(WorkspaceModel ws)
    {
        double maxTileBottom = ws.Tiles.Count > 0 ? ws.Tiles.Max(t => t.Y + t.HeightPixels) + 120 : 600;
        double maxGroupBottom = ws.Groups.Count > 0 ? ws.Groups.Max(g => g.Y + 120) : 600;
        return Math.Max(maxTileBottom, maxGroupBottom);
    }

    private void InitializeWorkspaces()
    {
        var wm = WorkspaceManager.Instance;
        wm.WorkspaceChanging += OnWorkspaceChanging;
        wm.WorkspaceChanged += OnWorkspaceChanged;
        wm.WorkspacePrewarmRequested += OnWorkspacePrewarmRequested;
        wm.RequestCreate += OnWorkspaceRequestCreate;
        wm.RequestRename += OnWorkspaceRequestRename;
        wm.RequestDelete += OnWorkspaceRequestDelete;
        wm.TileMoved += OnWorkspaceTileMoved;
        PreviewKeyDown += OnWorkspacesPreviewKeyDown;
        Loaded += (_, _) => ScheduleIdleWorkspacePrewarm();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) ScheduleIdleWorkspacePrewarm(); };
    }

    private void OnWorkspacePrewarmRequested(string workspaceId)
    {
        if (string.Equals(_activeCanvas?.Workspace?.Id, workspaceId, StringComparison.OrdinalIgnoreCase)) return;
        var ws = WorkspaceManager.Instance.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws == null) return;
        var canvas = GetOrCreateCanvas(ws);
        EnsureCanvasNaturalHeight(canvas, ws);

        if (!canvas.IsMeasureValid || canvas.ActualWidth <= 0)
        {
            ParkCanvas(canvas);
        }
    }

    private void ScheduleIdleWorkspacePrewarm()
    {
        _idlePrewarmCts?.Cancel();
        _idlePrewarmCts = new CancellationTokenSource();
        var token = _idlePrewarmCts.Token;

        Dispatcher.InvokeAsync(async () =>
        {
            foreach (var ws in WorkspaceManager.Instance.Workspaces.ToList())
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                if (token.IsCancellationRequested || !IsVisible || _isTransitionAnimating) return;

                var canvas = GetOrCreateCanvas(ws);
                if (canvas == _activeCanvas) continue;
                if (canvas.IsMeasureValid && canvas.ActualWidth > 0 && canvas.Visibility == Visibility.Hidden) continue;

                EnsureCanvasNaturalHeight(canvas, ws);
                ParkCanvas(canvas);
            }
        }, DispatcherPriority.ContextIdle).FireAndForget("MainWindow.Workspaces.IdlePrewarm");
    }

    private static void PrewarmCanvasCache(WorkspaceCanvasControl canvas)
    {
        if (canvas.CacheMode != null) return;
        canvas.CacheMode = new BitmapCache
        {
            RenderAtScale = 1.0,
            EnableClearType = false,
            SnapsToDevicePixels = false
        };
    }

    private void OnWorkspaceRequestCreate()
    {
        var wm = WorkspaceManager.Instance;
        if (!wm.CanCreateWorkspace) return;

        string defaultName = $"Workspace {wm.Workspaces.Count + 1}";
        var result = WorkspaceEditDialog.Show(this, defaultName, "Desktop24", isCreating: true);
        if (result.HasValue)
        {
            var (name, icon) = result.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                wm.CreateWorkspace(name, icon);
            }
        }
    }

    private void OnWorkspaceRequestRename(WorkspaceModel ws)
    {
        if (ws == null) return;
        var result = WorkspaceEditDialog.Show(this, ws.Name, ws.IconSymbol);
        if (result.HasValue)
        {
            var (newName, newIcon) = result.Value;
            if (!string.IsNullOrWhiteSpace(newName) &&
                (!string.Equals(newName, ws.Name, StringComparison.Ordinal) ||
                 !string.Equals(newIcon, ws.IconSymbol, StringComparison.Ordinal)))
            {
                WorkspaceManager.Instance.UpdateWorkspace(ws.Id, newName, newIcon);
            }
        }
    }

    private void OnWorkspaceRequestDelete(WorkspaceModel ws)
    {
        if (ws == null) return;
        bool confirmed = MetroDialog.Confirm(this, new MetroConfirmOptions
        {
            Title = "Delete Workspace",
            Message = $"Delete \"{ws.Name}\"?",
            Detail = "All tiles in this workspace will be removed.",
            ConfirmText = "Delete Workspace",
            IsDestructive = true,
            SidebarIcon = TryFindResource("RecycleBinVectorImage") as ImageSource
        });

        if (confirmed)
        {
            CleanupWorkspaceCanvas(ws.Id);
            WorkspaceManager.Instance.DeleteWorkspace(ws.Id);
        }
    }

    private void OnWorkspaceTileMoved()
    {
        _historyService.Clear();
        ClearTileSelection();
        UpdateLayoutMetrics();
        UpdateCanvasHeight();
        UpdateExposedAddSlots();
        if (_activeCanvas != null && _activeCanvas.Workspace != null)
        {
            EnsureCanvasNaturalHeight(_activeCanvas, _activeCanvas.Workspace);
        }
    }

    private void OnWorkspaceChanging(WorkspaceModel? outgoing, WorkspaceModel incoming)
    {
        _lastOutgoingWorkspace = outgoing;
        if (outgoing != null)
        {
            if (ContentScrollViewer != null)
            {
                outgoing.ScrollOffset = ContentScrollViewer.VerticalOffset;
            }
            InvokeOnDormant(outgoing.Tiles);
        }
    }

    private void OnWorkspaceChanged(WorkspaceModel incoming)
    {
        TransitionToWorkspace(incoming);
    }

    private void TransitionToWorkspace(WorkspaceModel target)
    {
        if (target == null) return;

        if (_isMetroTubeOpen)
        {
            SetMetroTubeOpen(false);
        }

        if (_activeCanvas?.Workspace is { } outgoingWs && ContentScrollViewer != null)
        {
            outgoingWs.ScrollOffset = ContentScrollViewer.VerticalOffset;
        }

        // If window is not yet loaded or not visible, perform instant swap
        if (!IsLoaded || !IsVisible || CanvasHostPanel == null)
        {
            ApplyWorkspaceData(target);
            UpdateCanvasHeight();
            if (ContentScrollViewer != null)
            {
                ContentScrollViewer.UpdateLayout();
                SmoothPhysicsScrollBehavior.ResetOffset(ContentScrollViewer, target.ScrollOffset);
            }
            return;
        }

        var incomingCanvas = GetOrCreateCanvas(target);

        // If same canvas as active and not animating, nothing to transition
        if (!_isTransitionAnimating && (_activeCanvas == null || _activeCanvas == incomingCanvas))
        {
            ApplyWorkspaceData(target);
            return;
        }

        // If already heading to this exact workspace during animation, no-op
        if (_isTransitionAnimating && _transitionTargetCanvas == incomingCanvas)
        {
            return;
        }

        _idlePrewarmCts?.Cancel();
        _idlePrewarmCts = null;

        var wm = WorkspaceManager.Instance;
        bool wasAnimating = _isTransitionAnimating;
        bool wasPriming = _isPrimingTransition;
        var previousTargetCanvas = _transitionTargetCanvas;

        CancelPrimeCallback();
        int animGen = ++_transitionAnimGen;

        EnsureCanvasNaturalHeight(incomingCanvas, target);
        PrewarmCanvasCache(incomingCanvas);
        InvokeOnDormant(target.Tiles);

        double outgoingHeight = CalculateWorkspaceMaxBottom(_activeCanvas?.Workspace ?? target);
        double incomingHeight = CalculateWorkspaceMaxBottom(target);
        if (MainCanvasGrid != null)
        {
            MainCanvasGrid.MinHeight = Math.Max(MainCanvasGrid.MinHeight, Math.Max(outgoingHeight, incomingHeight));
        }

        double direction;
        WorkspaceCanvasControl? outgoingCanvas;
        if (!wasAnimating)
        {
            int outgoingIndex = _lastOutgoingWorkspace != null ? wm.Workspaces.IndexOf(_lastOutgoingWorkspace) : -1;
            int incomingIndex = wm.Workspaces.IndexOf(target);
            direction = incomingIndex >= outgoingIndex ? 1.0 : -1.0;
            _baseScrollOffset = ContentScrollViewer?.VerticalOffset ?? 0.0;
            outgoingCanvas = _activeCanvas;
        }
        else
        {
            int currentTargetIndex = _transitionTargetModel != null ? wm.Workspaces.IndexOf(_transitionTargetModel) : -1;
            int newTargetIndex = wm.Workspaces.IndexOf(target);
            direction = newTargetIndex >= currentTargetIndex ? 1.0 : -1.0;

            if (wasPriming)
            {
                if (previousTargetCanvas != null && previousTargetCanvas != incomingCanvas && previousTargetCanvas != _transitionOutgoingCanvas)
                {
                    ParkCanvas(previousTargetCanvas);
                }
                outgoingCanvas = _transitionOutgoingCanvas;
            }
            else
            {
                if (_transitionOutgoingCanvas != null && _transitionOutgoingCanvas != incomingCanvas && _transitionOutgoingCanvas != previousTargetCanvas)
                {
                    ParkCanvas(_transitionOutgoingCanvas);
                }
                outgoingCanvas = previousTargetCanvas ?? _activeCanvas;
            }
        }

        if (outgoingCanvas == incomingCanvas)
        {
            outgoingCanvas = null;
        }

        if (outgoingCanvas != null)
        {
            if (outgoingCanvas.Workspace != null)
            {
                EnsureCanvasNaturalHeight(outgoingCanvas, outgoingCanvas.Workspace);
            }
            PrewarmCanvasCache(outgoingCanvas);
            if (!wasAnimating)
            {
                PrepareCanvasForEntry(outgoingCanvas, 0.0, 0.0, 1.0);
                ActivateCanvasVisual(outgoingCanvas);
                outgoingCanvas.Visibility = Visibility.Visible;
            }
            Panel.SetZIndex(outgoingCanvas, 0);
        }

        double enterOffsetY = _baseScrollOffset - target.ScrollOffset;
        var inTransform = PrepareCanvasForEntry(
            incomingCanvas,
            direction * TransitionEnterOffsetDip,
            enterOffsetY,
            TransitionPrimeOpacity);
        ActivateCanvasVisual(incomingCanvas);
        incomingCanvas.Visibility = Visibility.Visible;
        Panel.SetZIndex(incomingCanvas, 1);

        _isTransitionAnimating = true;
        _transitionDirection = direction;
        _transitionOutgoingCanvas = outgoingCanvas;
        _transitionTargetCanvas = incomingCanvas;
        _transitionTargetModel = target;

        if (WorkspaceTransitionShield != null) WorkspaceTransitionShield.Visibility = Visibility.Visible;
        SidebarRail?.SetTransitionTooltipsSuppressed(true);
        TileControl.SetRevealSuppressed(true);
        _transitionTeardownCts?.Cancel();
        _transitionTeardownCts = null;

        ApplyWorkspaceData(target, skipCanvasVisibility: true, deferTrackerUpdate: true);

        PrimeAndStartTransition(animGen, outgoingCanvas, incomingCanvas, inTransform, direction, wasAnimating);
    }

    private void CancelPrimeCallback()
    {
        if (_primeRenderHandler != null)
        {
            CompositionTarget.Rendering -= _primeRenderHandler;
            _primeRenderHandler = null;
        }
        _isPrimingTransition = false;
    }

    private void PrimeAndStartTransition(
        int animGen,
        WorkspaceCanvasControl? outgoingCanvas,
        WorkspaceCanvasControl incomingCanvas,
        TranslateTransform inTransform,
        double direction,
        bool isInterrupt)
    {
        _isPrimingTransition = true;
        long primeStart = Stopwatch.GetTimestamp();
        TimeSpan firstRenderTime = TimeSpan.MinValue;
        int primeTicks = 0;

        _primeRenderHandler = (_, args) =>
        {
            if (animGen != _transitionAnimGen || !_isTransitionAnimating)
            {
                CancelPrimeCallback();
                return;
            }

            primeTicks++;
            double elapsedMs = (Stopwatch.GetTimestamp() - primeStart) * 1000.0 / Stopwatch.Frequency;
            if (args is RenderingEventArgs renderingArgs)
            {
                if (firstRenderTime == TimeSpan.MinValue)
                {
                    firstRenderTime = renderingArgs.RenderingTime;
                    return;
                }
                if (renderingArgs.RenderingTime == firstRenderTime)
                {
                    return;
                }
            }

            bool ready = incomingCanvas.IsArrangeValid && incomingCanvas.ActualWidth > 0 && elapsedMs >= 9.0;
            if (!ready && primeTicks < 12)
            {
                return;
            }

            CancelPrimeCallback();
            StartPrimedAnimations(animGen, outgoingCanvas, incomingCanvas, inTransform, direction, isInterrupt);
        };

        CompositionTarget.Rendering += _primeRenderHandler;
    }

    private void StartPrimedAnimations(
        int animGen,
        WorkspaceCanvasControl? outgoingCanvas,
        WorkspaceCanvasControl incomingCanvas,
        TranslateTransform inTransform,
        double direction,
        bool isInterrupt)
    {
        if (animGen != _transitionAnimGen || !_isTransitionAnimating) return;

        bool hasOutgoing = outgoingCanvas != null
            && outgoingCanvas != incomingCanvas
            && outgoingCanvas.RenderTransform is TranslateTransform;

        if (hasOutgoing && outgoingCanvas!.RenderTransform is TranslateTransform outTransform)
        {
            var exitDuration = TimeSpan.FromMilliseconds(isInterrupt ? 55 : 75);
            double exitStartX = isInterrupt ? outTransform.X : 0.0;
            double exitTargetX = exitStartX - (direction * TransitionExitOffsetDip);

            var outXAnim = new DoubleAnimation
            {
                To = exitTargetX,
                Duration = exitDuration,
                EasingFunction = TransitionExitEasing,
                FillBehavior = FillBehavior.HoldEnd
            };

            var outOpAnim = new DoubleAnimation
            {
                To = 0.0,
                Duration = exitDuration,
                EasingFunction = TransitionExitEasing,
                FillBehavior = FillBehavior.HoldEnd
            };

            outTransform.BeginAnimation(TranslateTransform.XProperty, outXAnim, HandoffBehavior.SnapshotAndReplace);
            outgoingCanvas.BeginAnimation(UIElement.OpacityProperty, outOpAnim, HandoffBehavior.SnapshotAndReplace);
        }

        // Sequential non-overlapping handoff: finish fading outgoing before incoming starts sliding over Acrylic.
        var enterBegin = TimeSpan.FromMilliseconds(hasOutgoing ? (isInterrupt ? 55 : 75) : 0);
        var inXAnim = new DoubleAnimation
        {
            From = direction * TransitionEnterOffsetDip,
            To = 0.0,
            BeginTime = enterBegin,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = TransitionEnterEasing,
            FillBehavior = FillBehavior.HoldEnd
        };

        var inOpAnim = new DoubleAnimation
        {
            From = TransitionPrimeOpacity,
            To = 1.0,
            BeginTime = enterBegin,
            Duration = TimeSpan.FromMilliseconds(85),
            EasingFunction = TransitionEnterFadeEasing,
            FillBehavior = FillBehavior.HoldEnd
        };

        inXAnim.Completed += (_, _) =>
        {
            if (animGen == _transitionAnimGen)
            {
                CompleteTransition();
            }
        };

        inTransform.BeginAnimation(TranslateTransform.XProperty, inXAnim);
        incomingCanvas.BeginAnimation(UIElement.OpacityProperty, inOpAnim);
    }

    private void CompleteTransition()
    {
        if (!_isTransitionAnimating) return;
        _isTransitionAnimating = false;
        CancelPrimeCallback();
        _transitionAnimGen++;

        _transitionTeardownCts?.Cancel();
        _transitionTeardownCts = new CancellationTokenSource();
        var token = _transitionTeardownCts.Token;

        var outgoingCanvas = _transitionOutgoingCanvas;
        var winnerCanvas = _transitionTargetCanvas;
        var winnerModel = _transitionTargetModel;
        _transitionOutgoingCanvas = null;
        if (winnerCanvas != null)
        {
            _activeCanvas = winnerCanvas;
        }
        _transitionTargetCanvas = null;
        _transitionTargetModel = null;

        // Phase 2: Defer visual tree cleanup and layout updates to ContextIdle
        // so the final resting frame presents in <0.5 ms without UI thread freezes.
        Dispatcher.InvokeAsync(async () =>
        {
            if (token.IsCancellationRequested) return;

            if (outgoingCanvas != null && outgoingCanvas != winnerCanvas)
            {
                ParkCanvas(outgoingCanvas);
            }

            if (winnerCanvas != null && winnerModel != null)
            {
                PrepareCanvasForEntry(winnerCanvas, 0.0, 0.0, 1.0);
                ActivateCanvasVisual(winnerCanvas);
                winnerCanvas.Visibility = Visibility.Visible;
                Panel.SetZIndex(winnerCanvas, 0);
                _activeCanvas = winnerCanvas;

                double targetMaxBottom = CalculateWorkspaceMaxBottom(winnerModel);
                if (MainCanvasGrid != null)
                {
                    MainCanvasGrid.MinHeight = Math.Max(MainCanvasGrid.MinHeight, targetMaxBottom);
                }

                UpdateCanvasHeight();

                if (ContentScrollViewer != null)
                {
                    SmoothPhysicsScrollBehavior.ResetOffset(ContentScrollViewer, winnerModel.ScrollOffset);
                }
            }

            try
            {
                // Phase 3: Brief grace window before restoring hit-testing, waking widgets, reveal, and dropping active cache
                await Task.Delay(50, token);
            }
            catch (TaskCanceledException ex)
            {
                Safe.Ignore(ex, "MainWindow.Workspaces.TeardownDelay");
                return;
            }

            if (token.IsCancellationRequested) return;

            if (!_isTransitionAnimating)
            {
                if (WorkspaceTransitionShield != null) WorkspaceTransitionShield.Visibility = Visibility.Collapsed;
                SidebarRail?.SetTransitionTooltipsSuppressed(false);
                if (_activeCanvas == winnerCanvas)
                {
                    if (winnerModel != null)
                    {
                        InvokeOnAwakened(winnerModel.Tiles);
                        _runningAppTracker?.UpdateTiles(winnerModel.Tiles);
                    }
                    TileControl.SetRevealSuppressed(false);
                    if (winnerCanvas != null && winnerCanvas.CacheMode != null)
                    {
                        winnerCanvas.CacheMode = null;
                    }
                }
            }

            if (!_isTransitionAnimating && IsVisible)
            {
                ScheduleIdleWorkspacePrewarm();
            }
        }, DispatcherPriority.ContextIdle).FireAndForget("MainWindow.Workspaces.TeardownTransition");
    }

    internal void ReleaseWorkspaceCachesOnHide()
    {
        _idlePrewarmCts?.Cancel();
        _idlePrewarmCts = null;

        if (_isTransitionAnimating)
        {
            CancelWorkspaceTransition();
        }

        _transitionTeardownCts?.Cancel();
        _transitionTeardownCts = null;

        foreach (var canvas in _canvasPool.Values)
        {
            if (canvas.CacheMode != null)
            {
                canvas.CacheMode = null;
            }

            PrepareCanvasForEntry(canvas, 0.0, 0.0);
            if (canvas == _activeCanvas)
            {
                ActivateCanvasVisual(canvas);
                canvas.Visibility = Visibility.Visible;
            }
            else
            {
                canvas.Visibility = Visibility.Collapsed;
            }
        }

        if (WorkspaceTransitionShield != null) WorkspaceTransitionShield.Visibility = Visibility.Collapsed;
        SidebarRail?.SetTransitionTooltipsSuppressed(false);
        TileControl.SetRevealSuppressed(false);
    }

    internal void CancelWorkspaceTransition()
    {
        bool wasAnimating = _isTransitionAnimating;
        _isTransitionAnimating = false;
        CancelPrimeCallback();
        _transitionAnimGen++;

        if (!wasAnimating) return;

        if (WorkspaceTransitionShield != null) WorkspaceTransitionShield.Visibility = Visibility.Collapsed;
        SidebarRail?.SetTransitionTooltipsSuppressed(false);
        TileControl.SetRevealSuppressed(false);

        _transitionTeardownCts?.Cancel();
        _transitionTeardownCts = null;

        var outgoing = _transitionOutgoingCanvas;
        var fallback = _transitionTargetCanvas ?? _activeCanvas;
        var fallbackModel = _transitionTargetModel ?? fallback?.Workspace;

        if (outgoing != null && outgoing != fallback)
        {
            ParkCanvas(outgoing);
        }

        if (fallback != null)
        {
            PrepareCanvasForEntry(fallback, 0.0, 0.0, 1.0);
            ActivateCanvasVisual(fallback);
            fallback.CacheMode = null;
            fallback.Visibility = Visibility.Visible;
            Panel.SetZIndex(fallback, 0);
            _activeCanvas = fallback;
        }

        _transitionOutgoingCanvas = null;
        _transitionTargetCanvas = null;
        _transitionTargetModel = null;

        if (fallbackModel != null)
        {
            ApplyWorkspaceData(fallbackModel, skipCanvasVisibility: true);
            double targetMaxBottom = CalculateWorkspaceMaxBottom(fallbackModel);
            if (MainCanvasGrid != null)
            {
                MainCanvasGrid.MinHeight = Math.Max(MainCanvasGrid.MinHeight, targetMaxBottom);
            }
            UpdateCanvasHeight();
            if (ContentScrollViewer != null)
            {
                SmoothPhysicsScrollBehavior.ResetOffset(ContentScrollViewer, fallbackModel.ScrollOffset);
            }
            InvokeOnAwakened(fallbackModel.Tiles);
            _runningAppTracker?.UpdateTiles(fallbackModel.Tiles);
        }
    }

    private void ApplyWorkspaceData(WorkspaceModel target, bool skipCanvasVisibility = false, bool deferTrackerUpdate = false)
    {
        if (!skipCanvasVisibility)
        {
            if (_activeCanvas != null && _activeCanvas.Workspace?.Id != target.Id)
            {
                _activeCanvas.Visibility = Visibility.Collapsed;
            }

            var targetCanvas = GetOrCreateCanvas(target);
            EnsureCanvasNaturalHeight(targetCanvas, target);
            PrepareCanvasForEntry(targetCanvas, 0.0, 0.0);
            ActivateCanvasVisual(targetCanvas);
            targetCanvas.Visibility = Visibility.Visible;
            _activeCanvas = targetCanvas;
        }

        DeferRunningAppTrackerUpdates = deferTrackerUpdate;
        try
        {
            Tiles = target.Tiles;
        }
        finally
        {
            DeferRunningAppTrackerUpdates = false;
        }
        Groups = target.Groups;

        GridPlacementService.SetActiveGroups(Groups);
        _historyService.SwitchWorkspace(target.Id);
        ClearTileSelection();

        if (target.IsLayoutDirty)
        {
            DiscoverGroupsFromTiles();
            EnsureGroupIndices();
            MigrateGroupColumnOffsets();
            UpdateLayoutMetrics();
            UpdateGroupHeaderPositions();
            UpdateCanvasHeight();
            UpdateExposedAddSlots();
            target.IsLayoutDirty = false;
        }
    }

    private static void InvokeOnDormant(IEnumerable<TileModel> tiles)
    {
        if (tiles == null) return;
        foreach (var tile in tiles)
        {
            try
            {
                var vm = tile.WidgetViewModel ?? tile.TileContent;
                if (vm is IDormancyAware dormantVm)
                {
                    dormantVm.OnDormant();
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "MainWindow.InvokeOnDormant");
            }
        }
    }

    private static void InvokeOnAwakened(IEnumerable<TileModel> tiles)
    {
        if (tiles == null) return;
        foreach (var tile in tiles)
        {
            try
            {
                var vm = tile.WidgetViewModel ?? tile.TileContent;
                if (vm is IDormancyAware awakenedVm)
                {
                    awakenedVm.OnAwakened();
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "MainWindow.InvokeOnAwakened");
            }
        }
    }

    private void OnWorkspacesPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Bypass if focus is inside any text input control (search, rename, dialog textboxes, password boxes)
        if (Keyboard.FocusedElement is TextBoxBase ||
            Keyboard.FocusedElement is PasswordBox)
        {
            return;
        }

        // Only handle Ctrl + Shift modifiers (AltGr safe: never Ctrl + Alt)
        var modifiers = Keyboard.Modifiers;
        if (modifiers != (ModifierKeys.Control | ModifierKeys.Shift))
        {
            return;
        }

        var wm = WorkspaceManager.Instance;
        var workspaces = wm.Workspaces;
        if (workspaces.Count == 0) return;

        int targetIndex = -1;

        // Number keys 1..9 (top row)
        if (e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            targetIndex = e.Key - Key.D1;
        }
        // Number keys 1..9 (numpad)
        else if (e.Key >= Key.NumPad1 && e.Key <= Key.NumPad9)
        {
            targetIndex = e.Key - Key.NumPad1;
        }
        // Left arrow: previous workspace
        else if (e.Key == Key.Left)
        {
            int currentIndex = wm.ActiveWorkspace != null ? workspaces.IndexOf(wm.ActiveWorkspace) : 0;
            if (currentIndex > 0)
            {
                targetIndex = currentIndex - 1;
            }
            else if (workspaces.Count > 1)
            {
                targetIndex = workspaces.Count - 1; // Wrap to last
            }
        }
        // Right arrow: next workspace
        else if (e.Key == Key.Right)
        {
            int currentIndex = wm.ActiveWorkspace != null ? workspaces.IndexOf(wm.ActiveWorkspace) : 0;
            if (currentIndex >= 0 && currentIndex < workspaces.Count - 1)
            {
                targetIndex = currentIndex + 1;
            }
            else if (workspaces.Count > 1)
            {
                targetIndex = 0; // Wrap to first
            }
        }

        if (targetIndex >= 0 && targetIndex < workspaces.Count)
        {
            var targetWs = workspaces[targetIndex];
            if (targetWs != wm.ActiveWorkspace)
            {
                wm.RequestPrewarm(targetWs.Id);
                wm.SwitchWorkspace(targetWs.Id);
                e.Handled = true;
            }
        }
    }
}
