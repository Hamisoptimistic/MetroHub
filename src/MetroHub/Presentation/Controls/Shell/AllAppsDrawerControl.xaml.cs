using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MetroHub.Core.Models;
using MetroHub.Core.Search;
using MetroHub.Core.Services;
using MetroHub.Presentation.Themes;
using MetroHub.Presentation.Shaders;
using MetroHub.Presentation.Messaging;
using MetroHub.Presentation.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MetroHub.Presentation.Controls
{
    public abstract class DrawerItem : ObservableObject
    {
        public virtual bool IsHeader => false;
    }

    public sealed class DrawerGroupHeader(string letter) : DrawerItem
    {
        public override bool IsHeader => true;
        public string Header => letter;
    }

    public sealed class DrawerAppRow(CatalogItemModel app) : DrawerItem
    {
        public CatalogItemModel App => app;
    }

    public sealed class SearchItemRowViewModel : ObservableObject, IDisposable
    {
        public Candidate Candidate { get; }
        public string DisplayName => Candidate.DisplayName;

        private string? _overrideSubtitle;
        public string? OverrideSubtitle
        {
            get => _overrideSubtitle;
            set
            {
                if (SetProperty(ref _overrideSubtitle, value))
                {
                    OnPropertyChanged(nameof(Subtitle));
                    OnPropertyChanged(nameof(SubtitleVisibility));
                }
            }
        }

        public string Subtitle
        {
            get
            {
                if (!string.IsNullOrEmpty(_overrideSubtitle)) return _overrideSubtitle;
                if (!string.IsNullOrEmpty(Candidate.Subtitle)) return Candidate.Subtitle;
                if (Candidate.Category == SearchCategory.Apps) return string.Empty;
                if (!Candidate.IsFolder)
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(Candidate.FullPathOrKey);
                        if (!string.IsNullOrEmpty(dir)) return dir;
                    }
                    catch (Exception ex)
                    {
                        Safe.Ignore(ex, "SearchItemRowViewModel.Subtitle.DirectoryName");
                    }
                }
                return Candidate.FullPathOrKey;
            }
        }

        public string FullPath => Candidate.FullPathOrKey;
        public bool IsFolder => Candidate.IsFolder || (!string.IsNullOrEmpty(FullPath) && Directory.Exists(FullPath));

        public bool IsExecutableOrScript
        {
            get
            {
                if (IsFolder || string.IsNullOrEmpty(FullPath)) return false;
                string ext = Path.GetExtension(FullPath).ToLowerInvariant();
                return ext is ".exe" or ".bat" or ".cmd" or ".ps1" or ".msc";
            }
        }

        public Visibility SubtitleVisibility => string.IsNullOrWhiteSpace(Subtitle) ? Visibility.Collapsed : Visibility.Visible;

        private bool _iconRequested;
        private bool _appModelHandlerAttached;
        private bool _isDiscarded;
        private ImageSource? _fileIcon;

        public bool IsIconRequested => _iconRequested;
        public bool IsDiscarded => _isDiscarded;
        public bool IsAppModelHandlerAttached => _appModelHandlerAttached;

        public long SessionId { get; }
        public Func<long>? SessionIdProvider { get; }
        public System.Threading.CancellationToken CancellationToken { get; }

        public ImageSource? Icon
        {
            get
            {
                EnsureIconLoading();

                if (Candidate.Tag is CatalogItemModel appModel)
                {
                    return appModel.Icon;
                }

                return _fileIcon;
            }
            private set
            {
                if (SetProperty(ref _fileIcon, value))
                {
                    NotifyIconProperties();
                }
            }
        }

        public Visibility CustomIconVisibility => Icon is not null ? Visibility.Visible : Visibility.Collapsed;
        public Wpf.Ui.Controls.SymbolRegular Symbol { get; }
        public Visibility SymbolVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;

        private string _categoryHeader = string.Empty;
        public string CategoryHeader
        {
            get => _categoryHeader;
            set
            {
                if (SetProperty(ref _categoryHeader, value))
                {
                    OnPropertyChanged(nameof(CategoryHeaderVisibility));
                }
            }
        }

        public Visibility CategoryHeaderVisibility => !string.IsNullOrEmpty(CategoryHeader) ? Visibility.Visible : Visibility.Collapsed;
        public string KindBadge { get; }
        public Visibility KindBadgeVisibility
        {
            get
            {
                // Only show badge for diverse Actions (e.g. Window, Calculator, Setting) where context is needed.
                // Hide for standard categories (Apps, Images, Code, etc.) and Cheat Sheet tips to eliminate clutter.
                if (Candidate.Category != SearchCategory.Actions) return Visibility.Collapsed;
                if (Candidate.Id.StartsWith("tip:", StringComparison.OrdinalIgnoreCase)) return Visibility.Collapsed;
                return !string.IsNullOrEmpty(KindBadge) ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public bool IsApp => Candidate.Category == SearchCategory.Apps;
        public CatalogItemModel? AppModel => Candidate.Tag as CatalogItemModel;

        public SearchItemRowViewModel(
            Candidate candidate,
            string categoryHeader = "",
            long sessionId = 0,
            Func<long>? sessionIdProvider = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            Candidate = candidate;
            _categoryHeader = categoryHeader;
            SessionId = sessionId;
            SessionIdProvider = sessionIdProvider;
            CancellationToken = cancellationToken;
            Symbol = SearchIconResolver.ResolveSymbol(candidate);
            KindBadge = SearchIconResolver.ResolveKindBadge(candidate);
        }

        public bool IsStale()
        {
            if (_isDiscarded) return true;
            if (CancellationToken.IsCancellationRequested) return true;
            if (SessionId != 0 && SessionIdProvider != null && SessionIdProvider() != SessionId) return true;
            return false;
        }

        private void EnsureIconLoading()
        {
            if (_iconRequested || IsStale()) return;
            _iconRequested = true;

            if (Candidate.Tag is CatalogItemModel appModel)
            {
                if (!_appModelHandlerAttached)
                {
                    _appModelHandlerAttached = true;
                    System.ComponentModel.PropertyChangedEventManager.AddHandler(appModel, OnAppModelPropertyChanged, nameof(CatalogItemModel.Icon));
                }
                _ = appModel.Icon;
            }
            else if (Candidate.Category != SearchCategory.Actions)
            {
                _fileIcon = IconExtractorService.GetFileOrExtensionIcon(
                    Candidate.FullPathOrKey,
                    Candidate.IsFolder,
                    onAsyncIconLoaded: updatedIcon =>
                    {
                        if (IsStale()) return;
                        var dispatcher = Application.Current?.Dispatcher;
                        if (dispatcher is null || dispatcher.CheckAccess())
                        {
                            if (!IsStale()) Icon = updatedIcon;
                        }
                        else
                        {
                            dispatcher.InvokeAsync(() =>
                            {
                                if (!IsStale()) Icon = updatedIcon;
                            }, System.Windows.Threading.DispatcherPriority.Background).FireAndForget("SearchItemRowViewModel.UpdateIcon");
                        }
                    },
                    cancellationToken: CancellationToken);
            }
        }

        public void Detach()
        {
            _isDiscarded = true;
            if (_appModelHandlerAttached && Candidate.Tag is CatalogItemModel appModel)
            {
                _appModelHandlerAttached = false;
                System.ComponentModel.PropertyChangedEventManager.RemoveHandler(appModel, OnAppModelPropertyChanged, nameof(CatalogItemModel.Icon));
            }
        }

        public void Dispose()
        {
            Detach();
            GC.SuppressFinalize(this);
        }

        private void OnAppModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (IsStale())
            {
                Detach();
                return;
            }

            if (e.PropertyName == nameof(CatalogItemModel.Icon))
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null || dispatcher.CheckAccess())
                {
                    if (!IsStale()) NotifyIconProperties();
                }
                else
                {
                    dispatcher.InvokeAsync(() =>
                    {
                        if (!IsStale()) NotifyIconProperties();
                    }, System.Windows.Threading.DispatcherPriority.Background).FireAndForget("SearchItemRowViewModel.NotifyIconProperties");
                }
            }
        }

        private void NotifyIconProperties()
        {
            OnPropertyChanged(nameof(Icon));
            OnPropertyChanged(nameof(CustomIconVisibility));
            OnPropertyChanged(nameof(SymbolVisibility));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF UserControl lifecycle manages disposable fields via Unloaded event.")]
    public sealed partial class AllAppsDrawerControl : UserControl, IShaderInputBlocker
    {
        public event EventHandler<CatalogItemModel>? AppPinRequested;
        public event EventHandler<CatalogItemModel>? AppUnpinRequested;
        public event EventHandler<string>? FilePinRequested;
        public event EventHandler<CatalogItemModel>? AppLaunchRequested;
        public event EventHandler? ShellHideRequested;
        public event EventHandler? Opened;
        public event EventHandler? Closing;
        public event EventHandler? Closed;
        public event EventHandler? RefreshRequested;

        public Func<CatalogItemModel, bool>? IsAppPinnedPredicate { get; set; }
        public Func<string, bool>? IsFilePinnedPredicate { get; set; }
        public event EventHandler<string>? FileUnpinRequested;

        public bool IsOpen { get; private set; }

        public double DrawerWidth => ActualWidth > 0 ? ActualWidth : (Width > 0 && !double.IsNaN(Width) ? Width : 340);

        private List<CatalogItemModel> _allApps = new();
        private Point _dragStartPoint;
        private CatalogItemModel? _draggedItem;
        private bool _isAppDragPotential;
        private bool _isAppsLoaded;
        private CatalogItemModel? _activeContextMenuItem;

        private readonly SearchOrchestrator _searchOrchestrator;
        private SearchItemRowViewModel? _draggedSearchRow;
        private bool _isSearchRowDragPotential;
        private CancellationTokenSource? _searchCts;
        private long _renderedSearchSessionId;
        private bool _isCommandGuideOpen;
        private readonly Dictionary<string, SearchItemRowViewModel> _activeSearchRows = new(StringComparer.OrdinalIgnoreCase);

        private void DetachAndClearSearchRows()
        {
            foreach (var row in _activeSearchRows.Values)
            {
                row.Detach();
            }
            _activeSearchRows.Clear();
        }

        private static readonly Brush SearchBorderFocusedBrush = CreateFrozenBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        private static readonly Brush SearchBorderUnfocusedBrush = CreateFrozenBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        private static readonly Brush UnpinRedBrush = ThemeTokens.StatusErrorBrush;
        private static readonly QuadraticEase TileRevealEasing = new() { EasingMode = EasingMode.EaseOut };

        private static SolidColorBrush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public ScrollViewer? GroupedScrollViewerControl => GroupedScrollViewer;
        private ScrollViewer? GroupedScrollViewer => GroupedViewContainer;
        public TextBox? SearchBoxControl => SearchBox;
        public ListBox? SearchResultsListBoxControl => SearchResultsListBox;
        internal SearchOrchestrator SearchOrchestratorInstance => _searchOrchestrator;
        public ListBox? RecentSuggestionsListBoxControl => RecentSuggestionsListBox;
        public Grid? NoResultsPanelControl => NoResultsPanel;
        public const int MaxZeroStateSuggestions = 15;
        public const int MaxGridZeroStateSuggestions = 15;
        public const int MaxListZeroStateSuggestions = 6;

        public RecentItemsViewMode RecentViewMode { get; set; } = RecentItemsViewMode.Grid;
        public DrawerDensity DrawerDensity { get; set; } = DrawerDensity.Relaxed;

        public void InitializeSettings(AppSettings? settings)
        {
            if (settings != null)
            {
                RecentViewMode = settings.RecentViewMode;
                ApplyRecentViewMode(RecentViewMode);
                DrawerDensity = settings.DrawerDensity;
                ApplyDrawerDensity(DrawerDensity);
            }
        }

        public void ApplyDrawerDensity(DrawerDensity density)
        {
            DrawerDensity = density;
            bool isRelaxed = density == DrawerDensity.Relaxed;

            Resources["DrawerGutterHoverRowPadding"] = isRelaxed ? new Thickness(10, 7, 10, 7) : new Thickness(8, 5, 8, 5);
            Resources["DrawerGutterHoverRowMargin"] = isRelaxed ? new Thickness(4, 1.5, 12, 1.5) : new Thickness(4, 1, 12, 1);
            Resources["DrawerAppIconBoxSize"] = isRelaxed ? 28.0 : 22.0;
            Resources["DrawerAppIconImageSize"] = isRelaxed ? 26.0 : 20.0;
            Resources["DrawerAppIconSymbolSize"] = isRelaxed ? 22.0 : 18.0;
            Resources["DrawerAccentPillHeight"] = 16.0;
            Resources["DrawerRecentTileHeight"] = isRelaxed ? 54.0 : 48.0;
            Resources["DrawerRecentTileImageSize"] = isRelaxed ? 28.0 : 24.0;
            Resources["DrawerRecentTileSymbolSize"] = isRelaxed ? 22.0 : 18.0;
        }

        public void ApplyRecentViewMode(RecentItemsViewMode mode)
        {
            RecentViewMode = mode;
            if (RecentSuggestionsListBox == null) return;

            if (mode == RecentItemsViewMode.Grid)
            {
                if (Resources["RecentGridTileTemplate"] is DataTemplate gridTemplate)
                    RecentSuggestionsListBox.ItemTemplate = gridTemplate;
                if (Resources["RecentGridItemsPanelTemplate"] is ItemsPanelTemplate gridPanel)
                    RecentSuggestionsListBox.ItemsPanel = gridPanel;
                RecentSuggestionsListBox.Margin = Resources["DrawerGutterRecentGridMargin"] is Thickness gridMargin
                    ? gridMargin
                    : new Thickness(12, 0, 12, 0);
                RecentSuggestionsListBox.Padding = new Thickness(0);
            }
            else
            {
                if (Resources["SearchItemRowTemplate"] is DataTemplate listTemplate)
                    RecentSuggestionsListBox.ItemTemplate = listTemplate;
                if (Resources["RecentListItemsPanelTemplate"] is ItemsPanelTemplate listPanel)
                    RecentSuggestionsListBox.ItemsPanel = listPanel;
                RecentSuggestionsListBox.Margin = new Thickness(0);
                RecentSuggestionsListBox.Padding = new Thickness(0);
            }
        }

        public AllAppsDrawerControl()
        {
            InitializeComponent();
            Visibility = Visibility.Collapsed;
            DrawerTranslate.X = 0;

            try
            {
                var settings = StorageService.LoadSettings();
                if (settings != null)
                {
                    RecentViewMode = settings.RecentViewMode;
                    DrawerDensity = settings.DrawerDensity;
                    ApplyDrawerDensity(DrawerDensity);
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "AllAppsDrawerControl.InitSettings");
            }

            _searchOrchestrator = new SearchOrchestrator(appsProvider: () => _allApps);
            _searchOrchestrator.SnapshotUpdated += OnSearchSnapshotUpdated;
            Unloaded += (s, e) =>
            {
                _searchCts?.Cancel();
                _searchCts?.Dispose();
                _searchCts = null;
                DetachAndClearSearchRows();
                if (RecentSuggestionsListBox?.ItemsSource is IEnumerable<SearchItemRowViewModel> oldRecent)
                {
                    foreach (var old in oldRecent) old.Detach();
                }
                _searchOrchestrator.Dispose();
            };

            SettingsService.Instance.SettingChanged += prop =>
            {
                if (prop is nameof(AppSettings.RecentViewMode) or nameof(AppSettings.ShowRecentApps) or nameof(AppSettings.DrawerDensity))
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        var s = SettingsService.Instance.Current;
                        RecentViewMode = s.RecentViewMode;
                        ApplyRecentViewMode(RecentViewMode);
                        DrawerDensity = s.DrawerDensity;
                        ApplyDrawerDensity(DrawerDensity);
                        if (IsOpen)
                        {
                            RefreshRecentSuggestions();
                        }
                    }).FireAndForget("AllAppsDrawerControl.OnSettingChanged");
                }
            };

            SearchActionRegistry.SidebarStoreProvider = () => CanvasMessenger.GetSidebarRail();
            SearchActionRegistry.IsFilePinned = path => IsFilePinnedPredicate?.Invoke(path) ?? false;
            SearchActionRegistry.PinFile = path => FilePinRequested?.Invoke(this, path);
            SearchActionRegistry.UnpinFile = path => FileUnpinRequested?.Invoke(this, path);
            SearchActionRegistry.IsAppPinned = app => IsAppPinnedPredicate?.Invoke(app) ?? false;
            SearchActionRegistry.PinApp = app => AppPinRequested?.Invoke(this, app);
            SearchActionRegistry.UnpinApp = app => AppUnpinRequested?.Invoke(this, app);
            SearchActionRegistry.LaunchApp = app =>
            {
                StorageService.RecordSearchLaunch(app.TargetPath ?? app.Name);
                AppLaunchRequested?.Invoke(this, app);
                Close();
                ShellHideRequested?.Invoke(this, EventArgs.Empty);
            };
            SearchActionRegistry.LaunchAppAsAdmin = app => LaunchAppAsAdmin(app);
            SearchActionRegistry.UninstallApp = app =>
            {
                AppUninstallService.RequestUninstall(app);
            };
        }

        public void Open()
        {
            if (IsOpen && Visibility == Visibility.Visible) return;

            IsOpen = true;
            DrawerTranslate.X = 0;
            Visibility = Visibility.Visible;

            if (!_isAppsLoaded || _allApps.Count == 0)
            {
                LoadApps();
            }
            else
            {
                RefreshRecentSuggestions(MaxZeroStateSuggestions);
            }

            PlayMicroDrift();

            Opened?.Invoke(this, EventArgs.Empty);
            SearchBox.Focus();
            if (GroupedScrollViewer != null)
            {
                SmoothPhysicsScrollBehavior.ResetOffset(GroupedScrollViewer, 0);
            }
        }

        public void Close()
        {
            if (!IsOpen && Visibility != Visibility.Visible) return;

            IsOpen = false;
            Closing?.Invoke(this, EventArgs.Empty);

            ResetMicroDrift();

            if (GroupedScrollViewer != null)
            {
                SmoothPhysicsScrollBehavior.ResetOffset(GroupedScrollViewer, 0);
            }

            Visibility = Visibility.Collapsed;
            ClearSearch();
            IconExtractorService.ClearPerFileCache();
            Closed?.Invoke(this, EventArgs.Empty);
        }

        private void PlayMicroDrift()
        {
            // Animate the whole drawer as ONE unit — no per-element stagger.
            // Animating X-axis individual elements kills ClearType subpixel rendering and
            // makes text look blurry/jumpy. A unified 8px Y-lift on the UserControl itself
            // keeps all text pixel-snapped and crisp throughout.
            ResetMicroDrift();

            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            const double DriftPx = 8.0;
            const double DriftMs = 140.0;

            // Y-lift: drawer slides up 8px from below, settles at 0
            var yAnim = new DoubleAnimation
            {
                From = DriftPx,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(DriftMs),
                EasingFunction = easing
            };

            // Opacity: from 0.6 (already mostly visible) to 1.0 — no jarring pop-in
            var opAnim = new DoubleAnimation
            {
                From = 0.6,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(DriftMs),
                EasingFunction = easing
            };

            // Once settled, clear animation clocks to restore ClearType pixel-snapping
            yAnim.Completed += (s, e) => ResetMicroDrift();

            DrawerTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim);
            BeginAnimation(UIElement.OpacityProperty, opAnim);
        }

        private void ResetMicroDrift()
        {
            // Clear animation clocks → WPF reverts to ClearType subpixel text rendering
            DrawerTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            DrawerTranslate.Y = 0.0;
            DrawerTranslate.X = 0.0;

            BeginAnimation(UIElement.OpacityProperty, null);
            Opacity = 1.0;
        }


        public void Toggle()
        {
            if (IsOpen)
            {
                Close();
            }
            else
            {
                Open();
            }
        }

        public void StartSearch(string initialText)
        {
            if (!IsOpen)
            {
                Open();
            }

            SearchBox.Text = initialText;
            SearchBox.CaretIndex = SearchBox.Text.Length;
            SearchBox.Focus();
        }

        public void AppendSearch(string text)
        {
            SearchBox.Focus();
            SearchBox.Text += text;
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }

        public static List<DrawerItem> CreateFlattenedDrawerItems(IEnumerable<CatalogItemModel> apps)
        {
            var orderedApps = apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var groups = new Dictionary<string, List<CatalogItemModel>>(StringComparer.OrdinalIgnoreCase);

            foreach (var app in orderedApps)
            {
                if (string.IsNullOrWhiteSpace(app.Name)) continue;

                char first = app.Name.TrimStart()[0];
                string header = char.IsLetter(first) ? char.ToUpperInvariant(first).ToString() : "#";

                if (!groups.TryGetValue(header, out var list))
                {
                    list = [];
                    groups[header] = list;
                }
                list.Add(app);
            }

            var result = new List<DrawerItem>(orderedApps.Count + groups.Count);
            foreach (var group in groups.OrderBy(g => g.Key == "#" ? "!" : g.Key, StringComparer.Ordinal))
            {
                result.Add(new DrawerGroupHeader(group.Key));
                foreach (var app in group.Value)
                {
                    result.Add(new DrawerAppRow(app));
                }
            }

            return result;
        }

        public void LoadApps(List<CatalogItemModel>? preloaded = null)
        {
            try
            {
                var apps = preloaded ?? InstalledAppsService.GetInstalledApps(forceRefresh: false);
                _allApps = apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
                var flatItems = CreateFlattenedDrawerItems(_allApps);

                GroupedItemsControl.ItemsSource = flatItems;
                _isAppsLoaded = true;

                // Prewarm icons in memory background
                CatalogItemModel.PrewarmMemoryCache(_allApps);

                RefreshRecentSuggestions(MaxZeroStateSuggestions);
            }
            catch (Exception ex)
            {
                Safe.Log("AllAppsDrawer.LoadApps", ex);
            }
        }

        public void RefreshRecentSuggestions(int maxCount = -1)
        {
            try
            {
                var currentSettings = SettingsService.Instance.Current;
                if (!currentSettings.ShowRecentApps)
                {
                    RecentSuggestionsListBox.ItemsSource = null;
                    RecentSuggestionsPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                ApplyRecentViewMode(RecentViewMode);

                int targetCount = (maxCount > 0 && maxCount != MaxZeroStateSuggestions)
                    ? maxCount
                    : (RecentViewMode == RecentItemsViewMode.Grid ? MaxGridZeroStateSuggestions : MaxListZeroStateSuggestions);

                var candidates = SearchOrchestrator.GetZeroStateSuggestions(_allApps, targetCount);
                if (candidates != null && candidates.Count > 0)
                {
                    // Prewarm icons for recent app candidates so they resolve in parallel before drawer slide-in finishes
                    var recentAppModels = candidates
                        .Select(c => c.Tag as CatalogItemModel)
                        .Where(a => a != null && !string.IsNullOrWhiteSpace(a.TargetPath))
                        .ToList();
                    if (recentAppModels.Count > 0)
                    {
                        CatalogItemModel.PrewarmMemoryCache(recentAppModels!, recentAppModels.Count);
                    }

                    if (RecentSuggestionsListBox.ItemsSource is IEnumerable<SearchItemRowViewModel> oldRecent)
                    {
                        foreach (var old in oldRecent) old.Detach();
                    }

                    var rows = new List<SearchItemRowViewModel>(candidates.Count);
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        rows.Add(new SearchItemRowViewModel(candidates[i]));
                    }

                    RecentSuggestionsListBox.ItemsSource = rows;
                    RecentSuggestionsPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    if (RecentSuggestionsListBox.ItemsSource is IEnumerable<SearchItemRowViewModel> oldRecent)
                    {
                        foreach (var old in oldRecent) old.Detach();
                    }
                    RecentSuggestionsListBox.ItemsSource = null;
                    RecentSuggestionsPanel.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                Safe.Log("AllAppsDrawer.RefreshRecentSuggestions", ex);
                if (RecentSuggestionsListBox != null)
                {
                    if (RecentSuggestionsListBox.ItemsSource is IEnumerable<SearchItemRowViewModel> oldRecent)
                    {
                        foreach (var old in oldRecent) old.Detach();
                    }
                    RecentSuggestionsListBox.ItemsSource = null;
                }
                if (RecentSuggestionsPanel != null)
                {
                    RecentSuggestionsPanel.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        public void TriggerRefresh()
        {
            PlayRefreshAnimation();
            RefreshRequested?.Invoke(this, EventArgs.Empty);
        }

        private void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            TriggerRefresh();
        }

        private void OnCommandGuideClick(object sender, RoutedEventArgs e)
        {
            OpenCommandGuide();
        }

        public void OpenCommandGuide()
        {
            if (_isCommandGuideOpen) return;
            _isCommandGuideOpen = true;
            try
            {
                var dlg = new MetroHub.Presentation.Dialogs.CommandGuideWindow(SettingsService.Instance.Current.Search)
                {
                    Owner = Window.GetWindow(this)
                };
                if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.SelectedInsertText))
                {
                    StartSearch(dlg.SelectedInsertText);
                }
            }
            finally
            {
                _isCommandGuideOpen = false;
            }
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            HandleDrawerPreviewKeyDown(e);
            if (!e.Handled)
            {
                base.OnPreviewKeyDown(e);
            }
        }

        internal void HandleDrawerPreviewKeyDown(KeyEventArgs e, ModifierKeys? modifiersOverride = null)
        {
            var modifiers = modifiersOverride ?? Keyboard.Modifiers;
            if (e.Key == Key.F1 && modifiers == ModifierKeys.None)
            {
                if (!e.IsRepeat)
                {
                    OpenCommandGuide();
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F5 && modifiers == ModifierKeys.None)
            {
                if (!e.IsRepeat)
                {
                    TriggerRefresh();
                }
                e.Handled = true;
            }
        }

        private void PlayRefreshAnimation()
        {
            if (RefreshIconRotation != null)
            {
                var anim = new DoubleAnimation
                {
                    From = 0,
                    To = 360,
                    Duration = TimeSpan.FromMilliseconds(750)
                };
                RefreshIconRotation.BeginAnimation(RotateTransform.AngleProperty, anim);
            }
        }

        private void UpdatePlaceholderVisibility()
        {
            bool hasText = !string.IsNullOrWhiteSpace(SearchBox.Text);
            bool isFocused = SearchBox.IsFocused;
            SearchPlaceholder.Visibility = (hasText || isFocused) ? Visibility.Collapsed : Visibility.Visible;
            ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
        {
            SearchBorder.Background = SearchBorderFocusedBrush;
            UpdatePlaceholderVisibility();
        }

        private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e)
        {
            SearchBorder.Background = SearchBorderUnfocusedBrush;
            UpdatePlaceholderVisibility();
        }

        private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            _pendingConfirm = null;
            string query = SearchBox.Text.Trim();
            bool hasText = !string.IsNullOrEmpty(query);

            UpdatePlaceholderVisibility();

            if (!hasText)
            {
                _searchCts?.Cancel();
                _searchCts?.Dispose();
                _searchCts = null;
                DetachAndClearSearchRows();
                _searchOrchestrator.SetQuery(string.Empty);
                GroupedViewContainer.Visibility = Visibility.Visible;
                SearchResultsListBox.Visibility = Visibility.Collapsed;
                SearchResultsListBox.ItemsSource = null;
                if (NoResultsPanel != null) NoResultsPanel.Visibility = Visibility.Collapsed;
                RefreshRecentSuggestions(MaxZeroStateSuggestions);
            }
            else
            {
                _searchCts?.Cancel();
                _searchCts?.Dispose();
                _searchCts = new CancellationTokenSource();
                GroupedViewContainer.Visibility = Visibility.Collapsed;
                SearchResultsListBox.Visibility = Visibility.Visible;
                _searchOrchestrator.SetQuery(query);
            }
        }

        internal void OnSearchSnapshotUpdated(SearchSnapshot snapshot)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, () =>
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text) || snapshot.IsEmpty)
                {
                    if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    {
                        DetachAndClearSearchRows();
                        SearchResultsListBox.ItemsSource = null;
                        if (NoResultsPanel != null) NoResultsPanel.Visibility = Visibility.Collapsed;
                    }
                    else if (snapshot.IsFinal)
                    {
                        DetachAndClearSearchRows();
                        SearchResultsListBox.ItemsSource = null;
                        UpdateNoResultsText(SearchBox.Text);
                        if (NoResultsPanel != null) NoResultsPanel.Visibility = Visibility.Visible;
                    }
                    return;
                }

                if (snapshot.SessionId != 0 && snapshot.SessionId != _searchOrchestrator.CurrentSessionId)
                {
                    return;
                }

                bool sameSession = snapshot.SessionId != 0 && snapshot.SessionId == _renderedSearchSessionId;
                if (!sameSession)
                {
                    DetachAndClearSearchRows();
                    _renderedSearchSessionId = snapshot.SessionId;
                }

                var flatRows = new List<SearchItemRowViewModel>();
                var currentBatchKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var currentToken = _searchCts?.Token ?? CancellationToken.None;

                foreach (var group in snapshot.Groups)
                {
                    bool isFirstInGroup = true;
                    foreach (var scoredResult in group.Items)
                    {
                        string header = isFirstInGroup ? group.Title : string.Empty;
                        isFirstInGroup = false;

                        string candidateKey = scoredResult.Candidate.Id;
                        currentBatchKeys.Add(candidateKey);

                        if (sameSession && _activeSearchRows.TryGetValue(candidateKey, out var existingRow))
                        {
                            // Reuse existing row across snapshot tiers within same search session
                            if (existingRow.CategoryHeader != header)
                            {
                                existingRow.CategoryHeader = header;
                            }
                            flatRows.Add(existingRow);
                        }
                        else
                        {
                            var newRow = new SearchItemRowViewModel(
                                scoredResult.Candidate,
                                header,
                                snapshot.SessionId,
                                () => _searchOrchestrator.CurrentSessionId,
                                currentToken);
                            _activeSearchRows[candidateKey] = newRow;
                            flatRows.Add(newRow);
                        }
                    }
                }

                // If same session, clean up rows that were dropped in the newer snapshot
                if (sameSession && _activeSearchRows.Count > currentBatchKeys.Count)
                {
                    var toRemove = new List<string>();
                    foreach (var kvp in _activeSearchRows)
                    {
                        if (!currentBatchKeys.Contains(kvp.Key))
                        {
                            kvp.Value.Detach();
                            toRemove.Add(kvp.Key);
                        }
                    }
                    foreach (var key in toRemove)
                    {
                        _activeSearchRows.Remove(key);
                    }
                }

                string? selectedId = (SearchResultsListBox.SelectedItem as SearchItemRowViewModel)?.Candidate.Id;
                int currentSelectedIndex = SearchResultsListBox.SelectedIndex;

                SearchResultsListBox.ItemsSource = flatRows;
                bool showNoResults = flatRows.Count == 0 && snapshot.IsFinal;
                if (showNoResults)
                {
                    UpdateNoResultsText(SearchBox.Text);
                }
                if (NoResultsPanel != null)
                {
                    NoResultsPanel.Visibility = showNoResults ? Visibility.Visible : Visibility.Collapsed;
                }

                if (flatRows.Count > 0)
                {
                    int newIndex = -1;
                    if (!string.IsNullOrEmpty(selectedId))
                    {
                        newIndex = flatRows.FindIndex(r => r.Candidate.Id == selectedId);
                    }

                    if (newIndex >= 0)
                    {
                        SearchResultsListBox.SelectedIndex = newIndex;
                    }
                    else if (currentSelectedIndex >= 0 && currentSelectedIndex < flatRows.Count)
                    {
                        SearchResultsListBox.SelectedIndex = currentSelectedIndex;
                    }
                    else
                    {
                        SearchResultsListBox.SelectedIndex = 0;
                    }
                }
            }).FireAndForget("AllAppsDrawerControl.OnSearchSnapshotUpdated");
        }

        private void UpdateNoResultsText(string? query)
        {
            if (NoResultsDetailTextBlock == null) return;

            string trimmed = query?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                NoResultsDetailTextBlock.Text = "No results found";
            }
            else
            {
                string displayQuery = trimmed.Length > 24 ? $"{trimmed[..24]}..." : trimmed;
                NoResultsDetailTextBlock.Text = $"No results found for \"{displayQuery}\"";
            }
        }

        private (string Id, long ExpiresAt)? _pendingConfirm;

        internal (string Id, long ExpiresAt)? PendingConfirm => _pendingConfirm;

        private void LaunchSearchItem(SearchItemRowViewModel row)
        {
            StorageService.RecordSearchLaunch(row.Candidate.Id);

            var allActions = row.Candidate.GetAllActions();
            var primary = row.Candidate.PrimaryAction ?? (allActions.Count > 0 ? allActions[0] : null);
            if (primary != null)
            {
                ExecuteCandidateActionAsync(row.Candidate.Id, primary.ExecuteAsync).FireAndForget("AllAppsDrawerControl.ExecuteCandidateAction");
                return;
            }

            if (row.IsApp && row.AppModel != null)
            {
                AppLaunchRequested?.Invoke(this, row.AppModel);
                Close();
                ShellHideRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (!string.IsNullOrWhiteSpace(row.Candidate.FullPathOrKey))
            {
                try
                {
                    var psi = new ProcessStartInfo(row.Candidate.FullPathOrKey)
                    {
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    Close();
                    ShellHideRequested?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    Safe.Log(ex, "AllAppsDrawer.LaunchSearchItem");
                }
            }
        }

        internal async Task ExecuteCandidateActionAsync(string candidateId, Func<ActionContext, Task<ActionResult>> action)
        {
            var confirmed = _pendingConfirm is { } p && p.Id == candidateId && Environment.TickCount64 < p.ExpiresAt;
            _pendingConfirm = null;

            try
            {
                var result = await action(new ActionContext(CancellationToken.None) { Confirmed = confirmed });
                HandleActionResult(candidateId, result);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // User cancelled UAC elevation. Normal user action, not an error.
                Safe.Ignore(ex, "AllAppsDrawerControl.UacCancelled");
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "AllAppsDrawerControl.CandidateActionCanceled");
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "SearchActionRunner");
                ShowActionMessage("That action failed.");
            }
        }

        internal void HandleActionResult(string candidateId, ActionResult result)
        {
            switch (result.Outcome)
            {
                case ActionOutcome.DismissDrawer:
                    Close();
                    ShellHideRequested?.Invoke(this, EventArgs.Empty);
                    break;

                case ActionOutcome.StayOpenAndRefresh:
                    if (SearchBox != null)
                    {
                        _searchOrchestrator?.UpdateQuery(SearchBox.Text.Trim());
                    }
                    break;

                case ActionOutcome.ShowMessage:
                    if (!string.IsNullOrEmpty(result.Message))
                    {
                        ShowActionMessage(result.Message);
                    }
                    break;

                case ActionOutcome.RequireConfirmation:
                    _pendingConfirm = (candidateId, Environment.TickCount64 + 4000);
                    if (!string.IsNullOrEmpty(result.Message))
                    {
                        ShowActionMessage(result.Message);
                    }
                    break;

                case ActionOutcome.PopulateSearchBox:
                    if (SearchBox != null && !string.IsNullOrEmpty(result.Message))
                    {
                        SearchBox.Text = result.Message;
                        SearchBox.CaretIndex = SearchBox.Text.Length;
                        SearchBox.Focus();
                    }
                    break;
            }
        }

        internal void ShowActionMessage(string message)
        {
            if (SearchResultsListBox?.SelectedItem is SearchItemRowViewModel row)
            {
                row.OverrideSubtitle = message;
            }
            else if (NoResultsDetailTextBlock != null)
            {
                NoResultsDetailTextBlock.Text = message;
                if (NoResultsPanel != null) NoResultsPanel.Visibility = Visibility.Visible;
            }
        }

        private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
        {
            HandleSearchBoxPreviewKeyDown(e);
        }

        internal void HandleSearchBoxPreviewKeyDown(KeyEventArgs e, ModifierKeys? modifiersOverride = null)
        {
            var modifiers = modifiersOverride ?? Keyboard.Modifiers;

            // Ctrl+Space triggers Peek on currently selected candidate without leaving the search box
            if (e.Key == Key.Space && (modifiers & ModifierKeys.Control) == ModifierKeys.Control && (modifiers & ModifierKeys.Alt) == ModifierKeys.None)
            {
                object? selectedItem = string.IsNullOrEmpty(SearchBox.Text)
                    ? RecentSuggestionsListBox?.SelectedItem ?? (RecentSuggestionsListBox?.Items.Count > 0 ? RecentSuggestionsListBox.Items[0] : null)
                    : SearchResultsListBox.SelectedItem ?? (SearchResultsListBox.Items.Count > 0 ? SearchResultsListBox.Items[0] : null);

                string? path = (selectedItem as SearchItemRowViewModel)?.FullPath ?? (selectedItem as Candidate)?.FullPathOrKey;
                if (!string.IsNullOrEmpty(path))
                {
                    string normalized = path.Trim().Trim('"');
                    if (PowerToysPeekLauncher.IsAvailable && Path.IsPathFullyQualified(normalized) && Path.Exists(normalized))
                    {
                        if (!e.IsRepeat)
                        {
                            PowerToysPeekLauncher.TryLaunchPreview(normalized);
                        }
                        e.Handled = true;
                        return;
                    }
                }
            }

            if (e.Key == Key.Down)
            {
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    if (RecentSuggestionsListBox != null && RecentSuggestionsListBox.Items.Count > 0 && RecentSuggestionsPanel.Visibility == Visibility.Visible)
                    {
                        int targetIndex = RecentSuggestionsListBox.SelectedIndex;
                        if (targetIndex < 0)
                        {
                            targetIndex = 0;
                        }
                        else if (targetIndex < RecentSuggestionsListBox.Items.Count - 1)
                        {
                            targetIndex++;
                        }
                        else
                        {
                            GroupedScrollViewer?.LineDown();
                            e.Handled = true;
                            return;
                        }

                        FocusRecentSuggestionItem(targetIndex);
                        e.Handled = true;
                        return;
                    }
                    else
                    {
                        GroupedScrollViewer?.LineDown();
                        e.Handled = true;
                        return;
                    }
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    int targetIndex = SearchResultsListBox.SelectedIndex;
                    if (targetIndex < 0)
                    {
                        targetIndex = 0;
                    }
                    else if (targetIndex < SearchResultsListBox.Items.Count - 1)
                    {
                        targetIndex++;
                    }
                    else
                    {
                        targetIndex = 0;
                    }

                    FocusSearchItem(targetIndex);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Up)
            {
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    if (RecentSuggestionsListBox != null && RecentSuggestionsListBox.Items.Count > 0 && RecentSuggestionsPanel.Visibility == Visibility.Visible)
                    {
                        int targetIndex = RecentSuggestionsListBox.SelectedIndex;
                        if (targetIndex <= 0)
                        {
                            targetIndex = RecentSuggestionsListBox.Items.Count - 1;
                        }
                        else
                        {
                            targetIndex--;
                        }

                        FocusRecentSuggestionItem(targetIndex);
                        e.Handled = true;
                        return;
                    }
                    else
                    {
                        GroupedScrollViewer?.LineUp();
                        e.Handled = true;
                        return;
                    }
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    int targetIndex = SearchResultsListBox.SelectedIndex;
                    if (targetIndex <= 0)
                    {
                        targetIndex = SearchResultsListBox.Items.Count - 1;
                    }
                    else
                    {
                        targetIndex--;
                    }

                    FocusSearchItem(targetIndex);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.PageDown)
            {
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    GroupedScrollViewer?.PageDown();
                    e.Handled = true;
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    int pageSize = GetSearchPageSize();
                    int targetIndex = Math.Min(SearchResultsListBox.Items.Count - 1, Math.Max(0, SearchResultsListBox.SelectedIndex) + pageSize);
                    FocusSearchItem(targetIndex);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.PageUp)
            {
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    GroupedScrollViewer?.PageUp();
                    e.Handled = true;
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    int pageSize = GetSearchPageSize();
                    int targetIndex = Math.Max(0, SearchResultsListBox.SelectedIndex - pageSize);
                    FocusSearchItem(targetIndex);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Enter)
            {
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    if (RecentSuggestionsListBox != null && RecentSuggestionsListBox.SelectedItem is SearchItemRowViewModel recentRow)
                    {
                        LaunchSearchItem(recentRow);
                        e.Handled = true;
                        return;
                    }
                    else if (RecentSuggestionsListBox != null && RecentSuggestionsListBox.Items.Count > 0 && RecentSuggestionsPanel.Visibility == Visibility.Visible)
                    {
                        RecentSuggestionsListBox.SelectedIndex = 0;
                        if (RecentSuggestionsListBox.SelectedItem is SearchItemRowViewModel topRecent)
                        {
                            LaunchSearchItem(topRecent);
                            e.Handled = true;
                            return;
                        }
                    }
                    else if (_allApps.Count > 0)
                    {
                        AppLaunchRequested?.Invoke(this, _allApps[0]);
                        Close();
                        ShellHideRequested?.Invoke(this, EventArgs.Empty);
                        e.Handled = true;
                        return;
                    }
                }
                else if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel row)
                {
                    LaunchSearchItem(row);
                    e.Handled = true;
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    SearchResultsListBox.SelectedIndex = 0;
                    if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel topRow)
                    {
                        LaunchSearchItem(topRow);
                        e.Handled = true;
                    }
                }
            }
            else if (e.Key == Key.Right)
            {
                if (string.IsNullOrEmpty(SearchBox.Text) && RecentSuggestionsListBox != null && RecentSuggestionsListBox.Items.Count > 0)
                {
                    OpenContextMenuForRecentSuggestionItem();
                    e.Handled = true;
                }
                else if (SearchBox.CaretIndex == SearchBox.Text.Length && SearchResultsListBox.Items.Count > 0)
                {
                    OpenContextMenuForCurrentSearchItem();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Back && string.IsNullOrEmpty(SearchBox.Text))
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    ClearSearch();
                    e.Handled = true;
                }
                else
                {
                    Close();
                    e.Handled = true;
                }
            }
        }

        private void FocusRecentSuggestionItem(int index)
        {
            if (RecentSuggestionsListBox != null && index >= 0 && index < RecentSuggestionsListBox.Items.Count)
            {
                RecentSuggestionsListBox.SelectedIndex = index;
                RecentSuggestionsListBox.ScrollIntoView(RecentSuggestionsListBox.SelectedItem);
                RecentSuggestionsListBox.UpdateLayout();

                if (RecentSuggestionsListBox.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem lbi)
                {
                    lbi.Focus();
                }
                else
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                    {
                        var container = RecentSuggestionsListBox.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
                        container?.Focus();
                    })).FireAndForget("AllAppsDrawerControl.FocusRecentContainer");
                }
            }
        }

        private void OnRecentSuggestionsKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (RecentSuggestionsListBox.SelectedItem is SearchItemRowViewModel row)
                {
                    LaunchSearchItem(row);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        }

        internal void HandleRecentSuggestionsPreviewKeyDown(KeyEventArgs e, ModifierKeys? modifiersOverride = null)
        {
            var modifiers = modifiersOverride ?? Keyboard.Modifiers;

            // Space triggers Peek when navigating recent suggestions (preserves Alt+Space for system menu)
            if (e.Key == Key.Space && (modifiers & ModifierKeys.Alt) == ModifierKeys.None)
            {
                var selectedItem = RecentSuggestionsListBox?.SelectedItem
                    ?? (RecentSuggestionsListBox?.Items.Count > 0 ? RecentSuggestionsListBox.Items[0] : null);
                string? path = (selectedItem as SearchItemRowViewModel)?.FullPath ?? (selectedItem as Candidate)?.FullPathOrKey;
                if (!string.IsNullOrEmpty(path))
                {
                    string normalized = path.Trim().Trim('"');
                    if (PowerToysPeekLauncher.IsAvailable && Path.IsPathFullyQualified(normalized) && Path.Exists(normalized))
                    {
                        if (!e.IsRepeat)
                        {
                            PowerToysPeekLauncher.TryLaunchPreview(normalized);
                        }
                        e.Handled = true;
                        return;
                    }
                }
            }
        }

        private void OnRecentSuggestionsPreviewKeyDown(object sender, KeyEventArgs e)
        {
            HandleRecentSuggestionsPreviewKeyDown(e);
            if (e.Handled) return;

            if (RecentViewMode == RecentItemsViewMode.List)
            {
                if (e.Key == Key.Right || e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift))
                {
                    OpenContextMenuForRecentSuggestionItem();
                    e.Handled = true;
                }
                else if (e.Key == Key.Left)
                {
                    SearchBox.Focus();
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    e.Handled = true;
                }
                else if (e.Key == Key.Up && RecentSuggestionsListBox.SelectedIndex == 0)
                {
                    SearchBox.Focus();
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    e.Handled = true;
                }
                else if (e.Key == Key.Down && RecentSuggestionsListBox.SelectedIndex >= RecentSuggestionsListBox.Items.Count - 1)
                {
                    GroupedScrollViewer?.LineDown();
                    e.Handled = true;
                }
                else if (e.Key == Key.Back)
                {
                    SearchBox.Focus();
                    if (!string.IsNullOrEmpty(SearchBox.Text))
                    {
                        SearchBox.Text = SearchBox.Text[..^1];
                        SearchBox.CaretIndex = SearchBox.Text.Length;
                    }
                    e.Handled = true;
                }
            }
            else
            {
                if (e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift))
                {
                    OpenContextMenuForRecentSuggestionItem();
                    e.Handled = true;
                }
                else if (e.Key == Key.Down && RecentSuggestionsListBox.SelectedIndex >= RecentSuggestionsListBox.Items.Count - 5)
                {
                    GroupedScrollViewer?.LineDown();
                    e.Handled = true;
                }
                else if (e.Key == Key.Up && RecentSuggestionsListBox.SelectedIndex >= 0 && RecentSuggestionsListBox.SelectedIndex < 5)
                {
                    SearchBox.Focus();
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    e.Handled = true;
                }
                else if (e.Key == Key.Left && RecentSuggestionsListBox.SelectedIndex == 0)
                {
                    SearchBox.Focus();
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    e.Handled = true;
                }
                else if (e.Key == Key.Back)
                {
                    SearchBox.Focus();
                    if (!string.IsNullOrEmpty(SearchBox.Text))
                    {
                        SearchBox.Text = SearchBox.Text[..^1];
                        SearchBox.CaretIndex = SearchBox.Text.Length;
                    }
                    e.Handled = true;
                }
            }
        }

        private void OnRecentSuggestionsPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Text))
            {
                SearchBox.Focus();
                SearchBox.Text += e.Text;
                SearchBox.CaretIndex = SearchBox.Text.Length;
                e.Handled = true;
            }
        }

        internal int GetSearchPageSize()
        {
            double height = SearchResultsListBox?.ActualHeight ?? 0;
            if (height <= 0 && ActualHeight > 0)
            {
                height = Math.Max(0, ActualHeight - 100);
            }
            if (height > 0)
            {
                int items = (int)Math.Floor(height / 44.0);
                return Math.Clamp(items, 3, 20);
            }
            return 8;
        }

        internal void FocusSearchItem(int index)
        {
            if (index >= 0 && index < SearchResultsListBox.Items.Count)
            {
                SearchResultsListBox.SelectedIndex = index;
                SearchResultsListBox.ScrollIntoView(SearchResultsListBox.SelectedItem);
                SearchResultsListBox.UpdateLayout();

                if (SearchResultsListBox.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem lbi)
                {
                    lbi.Focus();
                }
                else
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                    {
                        var container = SearchResultsListBox.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
                        container?.Focus();
                    })).FireAndForget("AllAppsDrawerControl.FocusSearchContainer");
                }
            }
        }

        private void OnSearchResultsKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel row)
                {
                    LaunchSearchItem(row);
                    e.Handled = true;
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    SearchResultsListBox.SelectedIndex = 0;
                    if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel topRow)
                    {
                        LaunchSearchItem(topRow);
                        e.Handled = true;
                    }
                }
            }
            else if (e.Key == Key.Escape)
            {
                ClearSearch();
                SearchBox.Focus();
                e.Handled = true;
            }
        }

        private void OnSearchResultsPreviewKeyDown(object sender, KeyEventArgs e)
        {
            HandleSearchResultsPreviewKeyDown(e);
        }

        internal void HandleSearchResultsPreviewKeyDown(KeyEventArgs e, ModifierKeys? modifiersOverride = null)
        {
            var modifiers = modifiersOverride ?? Keyboard.Modifiers;

            // Space triggers Peek when navigating the results list (preserves Alt+Space for system menu)
            if (e.Key == Key.Space && (modifiers & ModifierKeys.Alt) == ModifierKeys.None)
            {
                var selectedItem = SearchResultsListBox.SelectedItem
                    ?? (SearchResultsListBox.Items.Count > 0 ? SearchResultsListBox.Items[0] : null);
                string? path = (selectedItem as SearchItemRowViewModel)?.FullPath ?? (selectedItem as Candidate)?.FullPathOrKey;
                if (!string.IsNullOrEmpty(path))
                {
                    string normalized = path.Trim().Trim('"');
                    if (PowerToysPeekLauncher.IsAvailable && Path.IsPathFullyQualified(normalized) && Path.Exists(normalized))
                    {
                        if (!e.IsRepeat)
                        {
                            PowerToysPeekLauncher.TryLaunchPreview(normalized);
                        }
                        e.Handled = true;
                        return;
                    }
                }
            }

            if (e.Key == Key.Right || e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift))
            {
                OpenContextMenuForCurrentSearchItem();
                e.Handled = true;
            }
            else if (e.Key == Key.Left)
            {
                SearchBox.Focus();
                SearchBox.CaretIndex = SearchBox.Text.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.Up && SearchResultsListBox.SelectedIndex <= 0)
            {
                // Smoothly return focus back to the search box when pressing Up from the top item
                SearchBox.Focus();
                SearchBox.CaretIndex = SearchBox.Text.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.Down && SearchResultsListBox.SelectedIndex >= SearchResultsListBox.Items.Count - 1)
            {
                // Smoothly wrap down from bottom item back to index 0
                if (SearchResultsListBox.Items.Count > 0)
                {
                    FocusSearchItem(0);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Home)
            {
                if (SearchResultsListBox.Items.Count > 0)
                {
                    FocusSearchItem(0);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.End)
            {
                if (SearchResultsListBox.Items.Count > 0)
                {
                    FocusSearchItem(SearchResultsListBox.Items.Count - 1);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.PageDown)
            {
                if (SearchResultsListBox.Items.Count > 0)
                {
                    int pageSize = GetSearchPageSize();
                    int targetIndex = Math.Min(SearchResultsListBox.Items.Count - 1, Math.Max(0, SearchResultsListBox.SelectedIndex) + pageSize);
                    FocusSearchItem(targetIndex);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.PageUp)
            {
                if (SearchResultsListBox.Items.Count > 0)
                {
                    int pageSize = GetSearchPageSize();
                    int currentIndex = SearchResultsListBox.SelectedIndex;
                    if (currentIndex <= 0)
                    {
                        SearchBox.Focus();
                        SearchBox.CaretIndex = SearchBox.Text.Length;
                    }
                    else
                    {
                        int targetIndex = Math.Max(0, currentIndex - pageSize);
                        FocusSearchItem(targetIndex);
                    }
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Enter)
            {
                if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel row)
                {
                    LaunchSearchItem(row);
                    e.Handled = true;
                }
                else if (SearchResultsListBox.Items.Count > 0)
                {
                    SearchResultsListBox.SelectedIndex = 0;
                    if (SearchResultsListBox.SelectedItem is SearchItemRowViewModel topRow)
                    {
                        LaunchSearchItem(topRow);
                        e.Handled = true;
                    }
                }
            }
            else if (e.Key == Key.Escape)
            {
                ClearSearch();
                SearchBox.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Back)
            {
                // Backspace while focused on results immediately moves focus back to search box
                SearchBox.Focus();
                if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    SearchBox.Text = SearchBox.Text[..^1];
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                }
                e.Handled = true;
            }
        }

        private void OnSearchResultsPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Text))
            {
                SearchBox.Focus();
                SearchBox.Text += e.Text;
                SearchBox.CaretIndex = SearchBox.Text.Length;
                e.Handled = true;
            }
        }

        private void OnClearSearchClick(object sender, RoutedEventArgs e)
        {
            ClearSearch();
        }

        private void ClearSearch()
        {
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = null;

            DetachAndClearSearchRows();
            SearchBox.Text = string.Empty;
            _searchOrchestrator?.SetQuery(string.Empty);
            UpdatePlaceholderVisibility();
            GroupedViewContainer.Visibility = Visibility.Visible;
            SearchResultsListBox.Visibility = Visibility.Collapsed;
            SearchResultsListBox.ItemsSource = null;
            if (NoResultsPanel != null) NoResultsPanel.Visibility = Visibility.Collapsed;
            RefreshRecentSuggestions(MaxZeroStateSuggestions);
        }

        private void OnAppRowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(this);
            _draggedItem = (sender as FrameworkElement)?.Tag as CatalogItemModel 
                           ?? ((sender as FrameworkElement)?.DataContext as DrawerAppRow)?.App
                           ?? (sender as FrameworkElement)?.DataContext as CatalogItemModel;
            _isAppDragPotential = _draggedItem != null;
        }

        private void OnAppRowPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_isAppDragPotential && e.LeftButton == MouseButtonState.Pressed && _draggedItem != null)
            {
                Point current = e.GetPosition(this);
                if (Math.Abs(current.X - _dragStartPoint.X) > 6 || Math.Abs(current.Y - _dragStartPoint.Y) > 6)
                {
                    _isAppDragPotential = false;
                    var itemToDrag = _draggedItem;
                    _draggedItem = null;

                    var data = new DataObject(typeof(CatalogItemModel), itemToDrag);
                    DragDrop.DoDragDrop(sender as DependencyObject ?? this, data, DragDropEffects.Copy);
                }
            }
        }

        private void OnAppRowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isAppDragPotential && _draggedItem != null)
            {
                // Single click to launch app
                StorageService.RecordSearchLaunch(_draggedItem.TargetPath ?? _draggedItem.Name);
                AppLaunchRequested?.Invoke(this, _draggedItem);
                _isAppDragPotential = false;
                _draggedItem = null;
            }
        }

        private void OnQuickPinClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            var item = (sender as FrameworkElement)?.Tag as CatalogItemModel
                       ?? ((sender as FrameworkElement)?.DataContext as DrawerAppRow)?.App
                       ?? (sender as FrameworkElement)?.DataContext as CatalogItemModel;

            if (item != null)
            {
                AppPinRequested?.Invoke(this, item);
            }
        }

        private void OnCategoryHeaderPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Category headers are non-interactive section labels; prevent clicking from selecting or launching items
            e.Handled = true;
        }

        private void OnSearchRowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(this);
            _draggedSearchRow = (sender as FrameworkElement)?.Tag as SearchItemRowViewModel
                             ?? (sender as FrameworkElement)?.DataContext as SearchItemRowViewModel;
            _isSearchRowDragPotential = _draggedSearchRow != null;
        }

        private void OnRecentGridTileMouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is not Border card) return;

            Point pos = e.GetPosition(card);
            bool glowEnabled = SettingsService.Instance.Current.EnableTileHoverGlow;
            UpdateTileRevealBrushes(card, pos, glowEnabled);

            if (card.Child is Grid grid)
            {
                var fillBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealFillBorder");
                if (fillBorder != null)
                {
                    if (glowEnabled)
                    {
                        var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = TileRevealEasing };
                        fillBorder.BeginAnimation(UIElement.OpacityProperty, anim);
                    }
                    else
                    {
                        fillBorder.BeginAnimation(UIElement.OpacityProperty, null);
                        fillBorder.Opacity = 0.0;
                    }
                }
                var edgeBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealEdgeBorder");
                if (edgeBorder != null)
                {
                    var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = TileRevealEasing };
                    edgeBorder.BeginAnimation(UIElement.OpacityProperty, anim);
                }
            }

            if (card.RenderTransform is ScaleTransform scale)
            {
                if (scale.IsFrozen)
                {
                    scale = scale.Clone();
                    card.RenderTransform = scale;
                }
                var scaleAnim = new DoubleAnimation(1.03, TimeSpan.FromMilliseconds(120)) { EasingFunction = TileRevealEasing };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
        }

        private void OnRecentGridTilePreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (sender is Border card)
            {
                Point pos = e.GetPosition(card);
                UpdateTileRevealBrushes(card, pos, SettingsService.Instance.Current.EnableTileHoverGlow);
            }

            OnSearchRowPreviewMouseMove(sender, e);
        }

        private void OnRecentGridTileMouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is not Border card) return;

            if (card.Child is Grid grid)
            {
                var fillBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealFillBorder");
                if (fillBorder != null)
                {
                    if (fillBorder.Opacity > 0)
                    {
                        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = TileRevealEasing };
                        fillBorder.BeginAnimation(UIElement.OpacityProperty, anim);
                    }
                }
                var edgeBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealEdgeBorder");
                if (edgeBorder != null)
                {
                    var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = TileRevealEasing };
                    edgeBorder.BeginAnimation(UIElement.OpacityProperty, anim);
                }
            }

            if (card.RenderTransform is ScaleTransform scale)
            {
                if (scale.IsFrozen)
                {
                    scale = scale.Clone();
                    card.RenderTransform = scale;
                }
                var scaleAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = TileRevealEasing };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
        }

        private static void UpdateTileRevealBrushes(Border card, Point pos, bool glowEnabled)
        {
            if (card.Child is not Grid grid) return;

            if (glowEnabled)
            {
                var fillBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealFillBorder");
                if (fillBorder?.Background is RadialGradientBrush fillBrush)
                {
                    if (fillBrush.IsFrozen)
                    {
                        fillBrush = fillBrush.Clone();
                        fillBorder.Background = fillBrush;
                    }
                    fillBrush.Center = pos;
                    fillBrush.GradientOrigin = pos;
                }
            }

            var edgeBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "RevealEdgeBorder");
            if (edgeBorder?.BorderBrush is RadialGradientBrush edgeBrush)
            {
                if (edgeBrush.IsFrozen)
                {
                    edgeBrush = edgeBrush.Clone();
                    edgeBorder.BorderBrush = edgeBrush;
                }

                if (edgeBrush.GradientStops.Count >= 2)
                {
                    var (primary, secondary) = TileControl.ResolveEdgeHighlightColors(
                        SettingsService.Instance.Current.EdgeHighlightStyle,
                        SystemAccentColorService.CurrentAccentColor);
                    if (edgeBrush.GradientStops[0].Color != primary) edgeBrush.GradientStops[0].Color = primary;
                    if (edgeBrush.GradientStops[1].Color != secondary) edgeBrush.GradientStops[1].Color = secondary;
                }

                edgeBrush.Center = pos;
                edgeBrush.GradientOrigin = pos;
            }
        }

        private void OnSearchRowPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_isSearchRowDragPotential && e.LeftButton == MouseButtonState.Pressed && _draggedSearchRow != null)
            {
                Point current = e.GetPosition(this);
                if (Math.Abs(current.X - _dragStartPoint.X) > 6 || Math.Abs(current.Y - _dragStartPoint.Y) > 6)
                {
                    _isSearchRowDragPotential = false;
                    var itemToDrag = _draggedSearchRow;
                    _draggedSearchRow = null;

                    if (itemToDrag.IsApp && itemToDrag.AppModel != null)
                    {
                        var data = new DataObject(typeof(CatalogItemModel), itemToDrag.AppModel);
                        DragDrop.DoDragDrop(sender as DependencyObject ?? this, data, DragDropEffects.Copy);
                    }
                    else if (!string.IsNullOrWhiteSpace(itemToDrag.Candidate.FullPathOrKey))
                    {
                        var fileDropList = new System.Collections.Specialized.StringCollection { itemToDrag.Candidate.FullPathOrKey };
                        var data = new DataObject();
                        data.SetFileDropList(fileDropList);
                        DragDrop.DoDragDrop(sender as DependencyObject ?? this, data, DragDropEffects.Copy);
                    }
                }
            }
        }

        private void OnSearchRowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isSearchRowDragPotential && _draggedSearchRow != null)
            {
                var row = _draggedSearchRow;
                _isSearchRowDragPotential = false;
                _draggedSearchRow = null;
                if (RecentSuggestionsListBoxControl != null && RecentSuggestionsListBoxControl.Items.Contains(row))
                {
                    RecentSuggestionsListBoxControl.SelectedItem = row;
                }
                else
                {
                    SearchResultsListBox.SelectedItem = row;
                }
                LaunchSearchItem(row);
            }
        }

        private void OnSearchRowContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var row = (sender as FrameworkElement)?.Tag as SearchItemRowViewModel
                   ?? (sender as FrameworkElement)?.DataContext as SearchItemRowViewModel
                   ?? (RecentSuggestionsListBoxControl != null ? RecentSuggestionsListBoxControl.SelectedItem as SearchItemRowViewModel : null)
                   ?? SearchResultsListBox.SelectedItem as SearchItemRowViewModel;

            if (row == null) return;
            if (RecentSuggestionsListBoxControl != null && RecentSuggestionsListBoxControl.Items.Contains(row))
            {
                RecentSuggestionsListBoxControl.SelectedItem = row;
            }
            else
            {
                SearchResultsListBox.SelectedItem = row;
            }

            var target = sender as UIElement
                         ?? (RecentSuggestionsListBoxControl != null && RecentSuggestionsListBoxControl.Items.Contains(row)
                             ? (UIElement)RecentSuggestionsListBoxControl
                             : (UIElement)SearchResultsListBox);

            OpenContextMenuForRow(row, target);
            e.Handled = true;
        }

        private void OpenContextMenuForRow(SearchItemRowViewModel row, UIElement target)
        {
            if (row == null) return;

            var actions = row.Candidate.GetAllActions();
            if (actions.Count == 0) return;

            var contextMenu = new ContextMenu
            {
                PlacementTarget = target,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Right,
                HorizontalOffset = 4,
                VerticalOffset = 0,
                DataContext = row
            };

            contextMenu.PreviewKeyDown += OnAppContextMenuPreviewKeyDown;

            foreach (var action in actions)
            {
                if (action.BeginGroup && contextMenu.Items.Count > 0)
                {
                    contextMenu.Items.Add(new Separator());
                }

                var menuItem = new MenuItem
                {
                    Header = action.Title,
                    InputGestureText = action.KeyGestureHint ?? string.Empty
                };

                if (action.Icon.Kind == CandidateIconKind.Symbol && action.Icon.Symbol != Wpf.Ui.Controls.SymbolRegular.Empty)
                {
                    menuItem.Icon = new Wpf.Ui.Controls.SymbolIcon
                    {
                        Symbol = action.Icon.Symbol,
                        FontSize = 18
                    };
                }

                if (action.IsDestructive)
                {
                    menuItem.Foreground = UnpinRedBrush;
                    if (menuItem.Icon is Wpf.Ui.Controls.SymbolIcon symIcon)
                    {
                        symIcon.Foreground = UnpinRedBrush;
                    }
                }

                menuItem.Click += async (_, _) =>
                {
                    contextMenu.IsOpen = false;
                    await ExecuteCandidateActionAsync(row.Candidate.Id, action.ExecuteAsync);
                };

                contextMenu.Items.Add(menuItem);
            }

            contextMenu.IsOpen = true;

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (contextMenu.Items.Count > 0 && contextMenu.Items[0] is MenuItem firstItem)
                {
                    firstItem.Focus();
                }
            })).FireAndForget("AllAppsDrawerControl.FocusContextMenuItem");
        }

        private void OpenContextMenuForCurrentSearchItem()
        {
            if (SearchResultsListBox.Items.Count == 0) return;

            int selIdx = SearchResultsListBox.SelectedIndex;
            if (selIdx < 0)
            {
                selIdx = 0;
                SearchResultsListBox.SelectedIndex = 0;
            }

            if (SearchResultsListBox.SelectedItem is not SearchItemRowViewModel row) return;

            var container = SearchResultsListBox.ItemContainerGenerator.ContainerFromIndex(selIdx) as ListBoxItem;
            if (container == null)
            {
                SearchResultsListBox.ScrollIntoView(row);
                SearchResultsListBox.UpdateLayout();
                container = SearchResultsListBox.ItemContainerGenerator.ContainerFromIndex(selIdx) as ListBoxItem;
            }

            OpenContextMenuForRow(row, container ?? (UIElement)SearchResultsListBox);
        }

        private void OpenContextMenuForRecentSuggestionItem()
        {
            if (RecentSuggestionsListBoxControl == null || RecentSuggestionsListBoxControl.Items.Count == 0) return;

            int selIdx = RecentSuggestionsListBoxControl.SelectedIndex;
            if (selIdx < 0)
            {
                selIdx = 0;
                RecentSuggestionsListBoxControl.SelectedIndex = 0;
            }

            if (RecentSuggestionsListBoxControl.SelectedItem is not SearchItemRowViewModel row) return;

            var container = RecentSuggestionsListBoxControl.ItemContainerGenerator.ContainerFromIndex(selIdx) as ListBoxItem;
            if (container == null)
            {
                RecentSuggestionsListBoxControl.ScrollIntoView(row);
                RecentSuggestionsListBoxControl.UpdateLayout();
                container = RecentSuggestionsListBoxControl.ItemContainerGenerator.ContainerFromIndex(selIdx) as ListBoxItem;
            }

            OpenContextMenuForRow(row, container ?? (UIElement)RecentSuggestionsListBoxControl);
        }

        private void OnAppContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (Resources["AppItemContextMenu"] is ContextMenu menu)
            {
                var item = (sender as FrameworkElement)?.Tag as CatalogItemModel
                           ?? ((sender as FrameworkElement)?.DataContext as DrawerAppRow)?.App
                           ?? (sender as FrameworkElement)?.DataContext as CatalogItemModel
                           ?? (SearchResultsListBox.SelectedItem as SearchItemRowViewModel)?.AppModel;
                if (item != null)
                {
                    _activeContextMenuItem = item;
                    menu.DataContext = item;
                    UpdatePinMenuItemState(menu, item);
                }
            }
        }

        private void OnAppContextMenuOpened(object sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu menu)
            {
                var item = GetCatalogItemFromMenu(menu) ?? _activeContextMenuItem;
                if (item != null)
                {
                    _activeContextMenuItem = item;
                    UpdatePinMenuItemState(menu, item);
                }
            }
        }


        private void OnAppContextMenuPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Left)
            {
                if (sender is ContextMenu menu)
                {
                    menu.IsOpen = false;
                    e.Handled = true;

                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                    {
                        if (SearchResultsListBox.SelectedItem != null && SearchResultsListBox.SelectedIndex >= 0)
                        {
                            FocusSearchItem(SearchResultsListBox.SelectedIndex);
                        }
                        else
                        {
                            SearchBox.Focus();
                            SearchBox.CaretIndex = SearchBox.Text.Length;
                        }
                    })).FireAndForget("AllAppsDrawerControl.DismissContextMenuLeft");
                }
            }
            else if (e.Key == Key.Escape)
            {
                if (sender is ContextMenu menu)
                {
                    menu.IsOpen = false;
                    e.Handled = true;

                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                    {
                        if (SearchResultsListBox.SelectedItem != null && SearchResultsListBox.SelectedIndex >= 0)
                        {
                            FocusSearchItem(SearchResultsListBox.SelectedIndex);
                        }
                        else
                        {
                            SearchBox.Focus();
                        }
                    })).FireAndForget("AllAppsDrawerControl.DismissContextMenuEscape");
                }
            }
        }

        private static MenuItem? FindMenuItemByName(ContextMenu menu, string name)
        {
            foreach (var item in menu.Items)
            {
                if (item is MenuItem mi && (mi.Name == name || mi.Header?.ToString()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true))
                {
                    return mi;
                }
            }
            return null;
        }

        private static MenuItem? FindPinMenuItem(ContextMenu menu)
        {
            return FindMenuItemByName(menu, "PinMenuItem");
        }

        private void UpdatePinMenuItemState(ContextMenu menu, CatalogItemModel item)
        {
            var pinItem = FindPinMenuItem(menu);
            if (pinItem != null)
            {
                bool isPinned = IsAppPinned(item);
                if (isPinned)
                {
                    pinItem.Header = "Unpin from MetroHub";
                    if (pinItem.Icon is Wpf.Ui.Controls.SymbolIcon sym)
                    {
                        sym.Symbol = Wpf.Ui.Controls.SymbolRegular.PinOff24;
                        sym.Foreground = UnpinRedBrush;
                    }
                    pinItem.Foreground = UnpinRedBrush;
                }
                else
                {
                    pinItem.Header = "Pin to MetroHub";
                    if (pinItem.Icon is Wpf.Ui.Controls.SymbolIcon sym)
                    {
                        sym.Symbol = Wpf.Ui.Controls.SymbolRegular.Pin24;
                        sym.ClearValue(Wpf.Ui.Controls.SymbolIcon.ForegroundProperty);
                    }
                    pinItem.ClearValue(MenuItem.ForegroundProperty);
                }
            }

            var pinSidebarItem = FindMenuItemByName(menu, "PinSidebarMenuItem");
            if (pinSidebarItem != null)
            {
                var rail = CanvasMessenger.GetSidebarRail();
                bool isPinnedSidebar = SidebarPinningService.IsCatalogItemPinnedToSidebar(rail, item);
                if (isPinnedSidebar)
                {
                    pinSidebarItem.Header = "Unpin from Sidebar";
                    if (pinSidebarItem.Icon is Wpf.Ui.Controls.SymbolIcon sym)
                    {
                        sym.Symbol = Wpf.Ui.Controls.SymbolRegular.PinOff24;
                        sym.Foreground = UnpinRedBrush;
                    }
                    pinSidebarItem.Foreground = UnpinRedBrush;
                }
                else
                {
                    pinSidebarItem.Header = "Pin to Sidebar";
                    if (pinSidebarItem.Icon is Wpf.Ui.Controls.SymbolIcon sym)
                    {
                        sym.Symbol = Wpf.Ui.Controls.SymbolRegular.Pin24;
                        sym.ClearValue(Wpf.Ui.Controls.SymbolIcon.ForegroundProperty);
                    }
                    pinSidebarItem.ClearValue(MenuItem.ForegroundProperty);
                }
            }
        }



        private bool IsAppPinned(CatalogItemModel? item)
        {
            if (item == null) return false;
            return IsAppPinnedPredicate?.Invoke(item) ?? false;
        }

        private CatalogItemModel? GetCatalogItemFromMenu(object? sender)
        {
            if (_activeContextMenuItem != null) return _activeContextMenuItem;

            if (sender is MenuItem menuItem)
            {
                if (menuItem.DataContext is CatalogItemModel directItem) return directItem;
                if (ItemsControl.ItemsControlFromItemContainer(menuItem) is ContextMenu icMenu && icMenu.DataContext is CatalogItemModel icItem) return icItem;
                if (menuItem.Parent is ContextMenu parentMenu && parentMenu.DataContext is CatalogItemModel pmItem) return pmItem;
            }
            else if (sender is ContextMenu menu)
            {
                if (menu.DataContext is CatalogItemModel cmItem) return cmItem;
                if (menu.PlacementTarget is FrameworkElement targetFe)
                {
                    if (targetFe.Tag is CatalogItemModel tagItem) return tagItem;
                    if (targetFe.DataContext is CatalogItemModel dcItem) return dcItem;
                }
            }
            return (RecentSuggestionsListBoxControl?.SelectedItem as SearchItemRowViewModel)?.AppModel
                   ?? (SearchResultsListBox.SelectedItem as SearchItemRowViewModel)?.AppModel;
        }

        private void OnContextMenuOpenClick(object sender, RoutedEventArgs e)
        {
            var item = _activeContextMenuItem ?? GetCatalogItemFromMenu(sender);
            if (item != null)
            {
                StorageService.RecordSearchLaunch(item.TargetPath ?? item.Name);
                AppLaunchRequested?.Invoke(this, item);
                Close();
                ShellHideRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void LaunchAppAsAdmin(CatalogItemModel? item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.TargetPath)) return;

            try
            {
                StorageService.RecordSearchLaunch(item.TargetPath ?? item.Name);
                string rawPath = item.TargetPath!;
                string execPath = IconExtractorService.ResolveExecutableTarget(rawPath);

                if (rawPath.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Contains("Terminal", StringComparison.OrdinalIgnoreCase))
                {
                    execPath = "wt.exe";
                }
                else if (rawPath.Contains("WindowsNotepad", StringComparison.OrdinalIgnoreCase))
                {
                    execPath = "notepad.exe";
                }
                else if (rawPath.Contains("Microsoft.Paint", StringComparison.OrdinalIgnoreCase))
                {
                    execPath = "mspaint.exe";
                }

                ProcessLauncherService.LaunchTargetAsync(execPath, item.Arguments, runAsAdmin: true, displayName: item.Name);

                // Close drawer and hide MetroHub on successful launch so elevated prompt and window come forward
                Close();
                ShellHideRequested?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "AllAppsDrawer.RunAsAdmin");
            }
        }

        private void OnContextMenuRunAsAdminClick(object sender, RoutedEventArgs e)
        {
            var item = _activeContextMenuItem ?? GetCatalogItemFromMenu(sender);
            LaunchAppAsAdmin(item);
        }

        private void OnContextMenuPinClick(object sender, RoutedEventArgs e)
        {
            OnContextMenuPinToggleClick(sender, e);
        }

        private void OnContextMenuPinToggleClick(object sender, RoutedEventArgs e)
        {
            var item = _activeContextMenuItem ?? GetCatalogItemFromMenu(sender);
            if (item == null) return;

            if (IsAppPinned(item))
            {
                AppUnpinRequested?.Invoke(this, item);
            }
            else
            {
                AppPinRequested?.Invoke(this, item);
            }
        }

        private void OnContextMenuPinToSidebarClick(object sender, RoutedEventArgs e)
        {
            var item = _activeContextMenuItem ?? GetCatalogItemFromMenu(sender);
            if (item == null) return;

            var rail = CanvasMessenger.GetSidebarRail();
            if (rail != null)
            {
                if (SidebarPinningService.IsCatalogItemPinnedToSidebar(rail, item))
                {
                    SidebarPinningService.UnpinCatalogItemFromSidebar(rail, item);
                }
                else
                {
                    SidebarPinningService.PinCatalogItem(rail, item);
                }
            }
        }

        private void OnContextMenuUninstallClick(object sender, RoutedEventArgs e)
        {
            var item = _activeContextMenuItem ?? GetCatalogItemFromMenu(sender);
            if (item != null)
            {
                AppUninstallService.RequestUninstall(item);
            }
        }
    }
}
