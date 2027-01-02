using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Windows.Media.Animation;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Core.Services.Catalog;
using MetroHub.Presentation.Dialogs;
using MetroHub.Presentation.Shaders;

namespace MetroHub.Presentation.Controls;

public sealed partial class SidebarRailControl : UserControl, ISidebarShortcutStore, IShaderInputBlocker
{
    public event EventHandler? AppsToggleRequested;
    public event EventHandler? AppsOpenRequested;
    public event EventHandler? MetroTubeToggleRequested;
    public event EventHandler? ShortcutsChanged;
    public event EventHandler<string?>? AddWebLinkRequested;
    public event EventHandler? SettingsRequested;

    public ObservableCollection<SidebarShortcutItem> Shortcuts { get; } = new();

    // Explicit ISidebarShortcutStore implementation (ObservableCollection<T> implements IReadOnlyList<T>)
    IReadOnlyList<SidebarShortcutItem> ISidebarShortcutStore.Shortcuts => Shortcuts;

    private AppSettings? _settings;
    private DispatcherTimer? _searchHoverTimer;
    private Point _dragStartPoint;
    private SidebarShortcutItem? _draggedItem;
    private bool _isDragging;
    private int _currentDropIndex = -1;
    private const string ShortcutDataFormat = "MetroHub.SidebarShortcut";
    private List<CatalogItemModel>? _cachedShortcutApps;
    private bool _isLoadingShortcutApps;
    private bool _suppressTransitionTooltips;

    public SidebarRailControl()
    {
        InitializeComponent();
        AddHandler(ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler(OnToolTipOpening));
        ShortcutsItemsControl.ItemsSource = Shortcuts;
        Unloaded += (s, e) => _searchHoverTimer?.Stop();
        MetroHub.Presentation.Controllers.WorkspaceManager.Instance.WorkspaceChanged += OnWorkspaceChanged;
        InstalledAppsService.AppsCatalogChanged += freshApps =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                _cachedShortcutApps = freshApps?.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }).FireAndForget("SidebarRailControl.AppsCatalogChanged");
        };
        SettingsService.Instance.SettingChanged += prop =>
        {
            if (prop is nameof(AppSettings.ShowWorkspacesButton) or
                        nameof(AppSettings.ShowAddShortcutButton) or
                        nameof(AppSettings.ShowPowerButton) or
                        nameof(AppSettings.SidebarPinned) or
                        nameof(AppSettings.SidebarAutoHide))
            {
                Dispatcher.InvokeAsync(ApplyButtonSettings).FireAndForget("SidebarRailControl.ApplyButtonSettings");
            }
        };
    }

    public void SetTransitionTooltipsSuppressed(bool suppressed)
    {
        _suppressTransitionTooltips = suppressed;
    }

    private void OnToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (_suppressTransitionTooltips)
        {
            e.Handled = true;
        }
    }

    private void OnWorkspaceChanged(WorkspaceModel incoming)
    {
        if (_isWorkspacesFolderExpanded)
        {
            ScrollToActiveWorkspace();
        }
    }

    public void ApplyButtonSettings()
    {
        var s = _settings ?? SettingsService.Instance.Current;
        if (WorkspacesCapsule != null)
            WorkspacesCapsule.Visibility = s.ShowWorkspacesButton ? Visibility.Visible : Visibility.Collapsed;
        if (AddShortcutButton != null)
            AddShortcutButton.Visibility = s.ShowAddShortcutButton ? Visibility.Visible : Visibility.Collapsed;
        if (PowerButton != null)
            PowerButton.Visibility = s.ShowPowerButton ? Visibility.Visible : Visibility.Collapsed;
        UpdateAppsToggleToolTip();
    }

    private void UpdateAppsToggleToolTip()
    {
        if (AppsToggleButton == null) return;
        var s = _settings ?? SettingsService.Instance.Current;
        bool shouldShow = s is { OpenDrawerOnSearchHover: false } && AppsToggleButton.Tag is not "Active";
        ToolTipService.SetIsEnabled(AppsToggleButton, shouldShow);
    }

    public void InitializeSettings(AppSettings settings)
    {
        _settings = settings;
        ApplyButtonSettings();

        Shortcuts.Clear();
        if (settings.SidebarShortcuts != null)
        {
            foreach (var item in settings.SidebarShortcuts.OrderBy(s => s.SortOrder))
            {
                Shortcuts.Add(item);
            }
        }
    }

    public void SetAppsDrawerActive(bool isActive)
    {
        if (AppsToggleButton != null)
        {
            AppsToggleButton.Tag = isActive ? "Active" : null;
            UpdateAppsToggleToolTip();
        }
    }

    private void OnAppsToggleClick(object sender, RoutedEventArgs e)
    {
        _searchHoverTimer?.Stop();
        UpdateAppsToggleToolTip();
        AppsToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnAppsToggleMouseEnter(object sender, MouseEventArgs e)
    {
        var settings = _settings ?? SettingsService.Instance.Current;
        if (!settings.OpenDrawerOnSearchHover || AppsToggleButton?.Tag is "Active")
        {
            return;
        }

        UpdateAppsToggleToolTip();

        if (_searchHoverTimer == null)
        {
            _searchHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _searchHoverTimer.Tick += (s, _) =>
            {
                _searchHoverTimer.Stop();
                if (AppsToggleButton != null && AppsToggleButton.IsMouseOver && AppsToggleButton.Tag is not "Active")
                {
                    AppsOpenRequested?.Invoke(this, EventArgs.Empty);
                }
            };
        }
        else
        {
            _searchHoverTimer.Stop();
        }

        _searchHoverTimer.Start();
    }

    private void OnAppsToggleMouseLeave(object sender, MouseEventArgs e)
    {
        _searchHoverTimer?.Stop();
    }

    private bool _isWorkspacesFolderExpanded;

    private void OnWorkspacesFolderToggleClick(object sender, RoutedEventArgs e)
    {
        _isWorkspacesFolderExpanded = !_isWorkspacesFolderExpanded;

        if (_isWorkspacesFolderExpanded)
        {
            if (WorkspacesFolderButton != null)
            {
                WorkspacesFolderButton.Tag = "Active";
            }
            ScrollToActiveWorkspace();
        }

        if (WorkspacesAccordionDrawer != null)
        {
            double targetHeight = _isWorkspacesFolderExpanded ? 280 : 0;
            double targetOpacity = _isWorkspacesFolderExpanded ? 1.0 : 0.0;

            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var heightAnimation = new DoubleAnimation
            {
                To = targetHeight,
                Duration = TimeSpan.FromMilliseconds(200),
                EasingFunction = ease
            };

            if (!_isWorkspacesFolderExpanded)
            {
                heightAnimation.Completed += (_, _) =>
                {
                    if (!_isWorkspacesFolderExpanded && WorkspacesFolderButton != null)
                    {
                        WorkspacesFolderButton.Tag = null;
                    }
                };
            }

            var opacityAnimation = new DoubleAnimation
            {
                To = targetOpacity,
                Duration = TimeSpan.FromMilliseconds(200),
                EasingFunction = ease
            };

            WorkspacesAccordionDrawer.BeginAnimation(FrameworkElement.MaxHeightProperty, heightAnimation);
            WorkspacesAccordionDrawer.BeginAnimation(UIElement.OpacityProperty, opacityAnimation);
        }
        else if (WorkspacesFolderButton != null)
        {
            WorkspacesFolderButton.Tag = _isWorkspacesFolderExpanded ? "Active" : null;
        }
    }

    private void ScrollToActiveWorkspace()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            var activeWs = MetroHub.Presentation.Controllers.WorkspaceManager.Instance.ActiveWorkspace;
            if (activeWs == null) return;

            var container = WorkspacesItemsControl?.ItemContainerGenerator.ContainerFromItem(activeWs) as FrameworkElement;
            if (container != null)
            {
                container.BringIntoView();
            }
            else if (WorkspacesScrollViewer != null)
            {
                int index = MetroHub.Presentation.Controllers.WorkspaceManager.Instance.Workspaces.IndexOf(activeWs);
                if (index >= 0)
                {
                    WorkspacesScrollViewer.ScrollToVerticalOffset(index * 38.0);
                }
            }
        }).FireAndForget("SidebarRailControl.ScrollToActiveWorkspace");
    }

    private void OnItemPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(this);
        if (sender is FrameworkElement fe && (fe.DataContext is SidebarShortcutItem item || (fe.Tag is SidebarShortcutItem tagItem && (item = tagItem) != null)))
        {
            _draggedItem = item;
        }
        else
        {
            _draggedItem = null;
        }
    }

    private void OnItemPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _draggedItem = null;
        _isDragging = false;
        HideDragIndicator();
    }

    private void OnItemPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedItem == null || _isDragging)
            return;

        Point currentPoint = e.GetPosition(this);
        Vector diff = _dragStartPoint - currentPoint;

        // Intentional threshold (12px) ensures normal clicks never trigger drag mode or indicator flashes
        double threshold = Math.Max(12.0, SystemParameters.MinimumVerticalDragDistance * 2.5);
        if (Math.Abs(diff.Y) > threshold || Math.Abs(diff.X) > threshold)
        {
            _isDragging = true;
            try
            {
                var data = new DataObject(ShortcutDataFormat, _draggedItem);
                DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "SidebarRailControl.DoDragDrop");
            }
            finally
            {
                _isDragging = false;
                _draggedItem = null;
                _currentDropIndex = -1;
                HideDragIndicator();
            }
        }
    }

    private void OnItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (sender is FrameworkElement fe && (fe.DataContext is SidebarShortcutItem item || (fe.Tag is SidebarShortcutItem tagItem && (item = tagItem) != null)))
            {
                if (!item.IsSeparator)
                {
                    LaunchShortcutInNewWindow(item);
                    e.Handled = true;
                }
            }
        }
    }

    private void OnShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SidebarShortcutItem item })
        {
            if (item.IsSeparator) return;

            bool runAsAdmin = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            LaunchShortcut(item, runAsAdmin);
        }
    }

    private static void LaunchShortcut(SidebarShortcutItem item, bool runAsAdmin = false)
    {
        try
        {
            if (item.IsSeparator) return;

            string target = item.Target;
            if (string.IsNullOrWhiteSpace(target)) return;

            var psi = new ProcessStartInfo
            {
                UseShellExecute = true
            };

            if (runAsAdmin)
            {
                psi.Verb = "runas";
            }

            switch (item.TargetType)
            {
                case SidebarShortcutType.SystemFolder:
                case SidebarShortcutType.CustomFolder:
                    if (Directory.Exists(target))
                    {
                        psi.FileName = "explorer.exe";
                        psi.Arguments = $"\"{target}\"";
                    }
                    else
                    {
                        psi.FileName = "explorer.exe";
                    }
                    break;

                case SidebarShortcutType.WebUrl:
                    psi.FileName = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                   target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        ? target
                        : "https://" + target;
                    break;

                case SidebarShortcutType.Application:
                case SidebarShortcutType.Command:
                default:
                    psi.FileName = target;
                    break;
            }

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "SidebarRailControl.LaunchShortcut");
        }
    }

    private static void LaunchShortcutInNewWindow(SidebarShortcutItem item)
    {
        try
        {
            if (item.IsSeparator) return;

            string target = item.Target;
            if (string.IsNullOrWhiteSpace(target)) return;

            switch (item.TargetType)
            {
                case SidebarShortcutType.SystemFolder:
                case SidebarShortcutType.CustomFolder:
                    if (Directory.Exists(target))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/n,\"{target}\"") { UseShellExecute = true });
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", "/n") { UseShellExecute = true });
                    }
                    break;

                case SidebarShortcutType.WebUrl:
                    string webTarget = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                       target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        ? target
                        : "https://" + target;
                    Process.Start(new ProcessStartInfo(webTarget) { UseShellExecute = true });
                    break;

                case SidebarShortcutType.Application:
                case SidebarShortcutType.Command:
                default:
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    break;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "SidebarRailControl.LaunchShortcutInNewWindow");
        }
    }

    private void OnAddShortcutClick(object sender, RoutedEventArgs e)
    {
        OpenAddShortcutContextMenu();
    }

    private void OnAddShortcutRightClick(object sender, MouseButtonEventArgs e)
    {
        OpenAddShortcutContextMenu();
        e.Handled = true;
    }

    private void OpenAddShortcutContextMenu()
    {
        if (AddShortcutButton.ContextMenu != null)
        {
            AddShortcutButton.ContextMenu.PlacementTarget = AddShortcutButton;
            AddShortcutButton.ContextMenu.Placement = PlacementMode.Right;
            AddShortcutButton.ContextMenu.IsOpen = true;
        }
    }

    private void OnAddSystemFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            var parts = tag.Split('|');
            if (parts.Length >= 3)
            {
                string key = parts[0];
                string title = parts[1];
                string icon = parts[2];

                string target = key switch
                {
                    "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                    "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    "Music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                    "Videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    "Settings" => "ms-settings:",
                    "ControlPanel" => "control.exe",
                    "Security" => "windowsdefender:",
                    _ => "explorer.exe"
                };

                var item = new SidebarShortcutItem
                {
                    Title = title,
                    Target = target,
                    TargetType = (key == "ControlPanel" || key == "Security" || key == "Settings") 
                        ? SidebarShortcutType.Command 
                        : SidebarShortcutType.SystemFolder,
                    IconSymbol = icon,
                    SortOrder = Shortcuts.Count,
                    IsRemovable = true
                };

                Shortcuts.Add(item);
                PersistShortcuts();
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private async void OnAddShortcutAppsSubmenuOpened(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not MenuItem appsMenu) return;

            if (_cachedShortcutApps != null && _cachedShortcutApps.Count > 0)
            {
                if (appsMenu.ItemsSource == null)
                {
                    appsMenu.ItemsSource = _cachedShortcutApps;
                }
                return;
            }

            if (_isLoadingShortcutApps) return;
            _isLoadingShortcutApps = true;

            try
            {
                var provider = CatalogService.GetProvider("installed_apps");
                if (provider != null)
                {
                    var items = await provider.GetItemsAsync();
                    var ordered = items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    _cachedShortcutApps = ordered;

                    appsMenu.ItemsSource = null;
                    appsMenu.Items.Clear();
                    appsMenu.ItemsSource = ordered;

                    CatalogItemModel.PrewarmMemoryCache(ordered);
                }
            }
            finally
            {
                _isLoadingShortcutApps = false;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "SidebarRailControl.OnAddShortcutAppsSubmenuOpened");
        }
    }

    private void OnAddShortcutAppItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is CatalogItemModel item)
        {
            SidebarPinningService.PinCatalogItem(this, item);
        }
    }

    public void SetMetroTubeActive(bool isActive)
    {
        if (MetroTubeButton == null) return;
        MetroTubeButton.Tag = isActive ? "Active" : null;
    }

    private void OnMetroTubeToggleClick(object sender, RoutedEventArgs e)
    {
        MetroTubeToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnAddWebLinkClick(object sender, RoutedEventArgs e)
    {
        AddWebLinkRequested?.Invoke(this, null);
    }

    private void OnBrowseLocalFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Select Folder to Pin to Sidebar"
            };

            var window = Window.GetWindow(this);
            if (dialog.ShowDialog(window) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                AddPathAsShortcut(dialog.FolderName);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "SidebarRailControl.BrowseLocalFolder");
        }
    }

    private void OnBrowseAppClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select Application to Pin to Sidebar",
                Filter = "Applications (*.exe;*.lnk)|*.exe;*.lnk|All Files (*.*)|*.*"
            };

            var window = Window.GetWindow(this);
            if (dialog.ShowDialog(window) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
            {
                AddPathAsShortcut(dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "SidebarRailControl.BrowseApp");
        }
    }

    private void OnRemoveShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            Shortcuts.Remove(item);
            ReindexSortOrders();
            PersistShortcuts();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            int index = Shortcuts.IndexOf(item);
            if (index > 0)
            {
                Shortcuts.Move(index, index - 1);
                ReindexSortOrders();
                PersistShortcuts();
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            int index = Shortcuts.IndexOf(item);
            if (index >= 0 && index < Shortcuts.Count - 1)
            {
                Shortcuts.Move(index, index + 1);
                ReindexSortOrders();
                PersistShortcuts();
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnShortcutContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            var item = menu.DataContext as SidebarShortcutItem
                ?? (menu.PlacementTarget as FrameworkElement)?.Tag as SidebarShortcutItem;
            if (item != null)
            {
                int index = Shortcuts.IndexOf(item);
                var moveUpItem = FindMenuItemByHeader(menu, "Move Up");
                if (moveUpItem != null) moveUpItem.IsEnabled = index > 0;

                var moveDownItem = FindMenuItemByHeader(menu, "Move Down");
                if (moveDownItem != null) moveDownItem.IsEnabled = index >= 0 && index < Shortcuts.Count - 1;
            }
        }
    }

    private void OnDividerContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            var item = menu.DataContext as SidebarShortcutItem
                ?? (menu.PlacementTarget as FrameworkElement)?.Tag as SidebarShortcutItem;
            if (item != null)
            {
                int index = Shortcuts.IndexOf(item);
                var moveUpItem = FindMenuItemByHeader(menu, "Move Up");
                if (moveUpItem != null) moveUpItem.IsEnabled = index > 0;

                var moveDownItem = FindMenuItemByHeader(menu, "Move Down");
                if (moveDownItem != null) moveDownItem.IsEnabled = index >= 0 && index < Shortcuts.Count - 1;
            }
        }
    }

    private static MenuItem? FindMenuItemByHeader(ContextMenu menu, string header)
    {
        foreach (var item in menu.Items)
        {
            if (item is MenuItem mi && string.Equals(mi.Header?.ToString(), header, StringComparison.OrdinalIgnoreCase))
            {
                return mi;
            }
        }
        return null;
    }

    private static SidebarShortcutItem? GetShortcutFromMenuItem(MenuItem menuItem)
    {
        if (menuItem.DataContext is SidebarShortcutItem directItem)
        {
            return directItem;
        }

        DependencyObject? current = menuItem;
        while (current != null)
        {
            if (current is ContextMenu contextMenu && contextMenu.PlacementTarget is FrameworkElement target)
            {
                return target.Tag as SidebarShortcutItem;
            }

            if (current is MenuItem parentMenuItem)
            {
                if (parentMenuItem.DataContext is SidebarShortcutItem item)
                {
                    return item;
                }
                current = parentMenuItem.Parent as DependencyObject;
            }
            else
            {
                current = LogicalTreeHelper.GetParent(current);
            }
        }

        return null;
    }

    private void OnChangeIconClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            if (menuItem.Tag is string newSymbol && !string.IsNullOrWhiteSpace(newSymbol))
            {
                item.IconSymbol = newSymbol;
                item.CustomIconPath = null;
                PersistShortcuts();
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void ReindexSortOrders()
    {
        for (int i = 0; i < Shortcuts.Count; i++)
        {
            Shortcuts[i].SortOrder = i;
        }
    }

    private void PersistShortcuts()
    {
        if (_settings != null)
        {
            _settings.SidebarShortcuts = Shortcuts.ToList();
            StorageService.SaveSettings(_settings);
        }
    }

    public void AddShortcutItem(SidebarShortcutItem item, int? insertIndex = null)
    {
        int targetIndex = insertIndex.HasValue
            ? Math.Clamp(insertIndex.Value, 0, Shortcuts.Count)
            : Shortcuts.Count;

        Shortcuts.Insert(targetIndex, item);
        ReindexSortOrders();
        PersistShortcuts();
        ShortcutsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool RemoveShortcutItem(SidebarShortcutItem item)
    {
        if (Shortcuts.Remove(item))
        {
            ReindexSortOrders();
            PersistShortcuts();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        return false;
    }

    public void SaveShortcutsState()
    {
        PersistShortcuts();
        ShortcutsChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static IReadOnlyList<ProcessStartInfo> CreateTerminalStartInfos(string folder)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        // Double a remaining trailing backslash (drive root like E:\) so Win32 quoting does not escape the closing quote.
        string safeDir = fullPath.EndsWith('\\') ? fullPath + "\\" : fullPath;
        string psEscaped = fullPath.Replace("'", "''", StringComparison.Ordinal);

        return
        [
            new ProcessStartInfo("wt.exe", $"-d \"{safeDir}\"") { WorkingDirectory = fullPath, UseShellExecute = true },
            new ProcessStartInfo("powershell.exe", $"-NoExit -Command \"Set-Location -LiteralPath '{psEscaped}'\"") { WorkingDirectory = fullPath, UseShellExecute = true },
            new ProcessStartInfo("cmd.exe", $"/K cd /d \"{safeDir}\"") { WorkingDirectory = fullPath, UseShellExecute = true }
        ];
    }

    private void OnOpenInTerminalClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem || GetShortcutFromMenuItem(menuItem) is not SidebarShortcutItem item)
        {
            return;
        }

        if (!Directory.Exists(item.Target))
        {
            return;
        }

        foreach (ProcessStartInfo psi in CreateTerminalStartInfos(item.Target))
        {
            try
            {
                Process.Start(psi);
                return;
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, $"SidebarRailControl.OpenTerminalInFolder.{psi.FileName}");
            }
        }
    }

    private void OnOpenInNewWindowClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            LaunchShortcutInNewWindow(item);
        }
    }

    private void OnRunAsAdminClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            LaunchShortcut(item, runAsAdmin: true);
        }
    }

    private void OnOpenFileLocationClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            try
            {
                string target = IconExtractorService.ResolveShortcutTarget(item.Target);
                if (File.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                }
                else if (Directory.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "SidebarRailControl.OpenFileLocation");
            }
        }
    }

    private void OnEditWebLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            var owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
            var result = WebLinkDialog.ShowEdit(owner, item.Target, item.Title, item.CustomIconPath);
            if (result != null)
            {
                item.Target = result.Url;
                item.Title = result.Title;
                if (!string.IsNullOrWhiteSpace(result.IconPath))
                {
                    item.CustomIconPath = null;
                    item.CustomIconPath = result.IconPath;
                }
                PersistShortcuts();
                ShortcutsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && GetShortcutFromMenuItem(menuItem) is SidebarShortcutItem item)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(item.Target))
                {
                    Clipboard.SetText(item.Target);
                }
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "SidebarRailControl.CopyPath");
            }
        }
    }

    private void OnAddSeparatorClick(object sender, RoutedEventArgs e)
    {
        var item = new SidebarShortcutItem
        {
            Title = "Divider",
            Target = string.Empty,
            TargetType = SidebarShortcutType.Separator,
            IconSymbol = "Subtract24",
            SortOrder = Shortcuts.Count,
            IsRemovable = true
        };

        Shortcuts.Add(item);
        PersistShortcuts();
        ShortcutsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddPathAsShortcut(string path, int? insertIndex = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        int targetIndex = insertIndex.HasValue
            ? Math.Clamp(insertIndex.Value, 0, Shortcuts.Count)
            : Shortcuts.Count;

        if (Directory.Exists(path))
        {
            string folderName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(folderName))
            {
                folderName = path;
            }

            string smartIcon = SidebarShortcutItem.DetectSmartIcon(path);
            string? customIcon = GetCustomFolderIcon(path);

            var item = new SidebarShortcutItem
            {
                Title = folderName,
                Target = path,
                TargetType = SidebarShortcutType.CustomFolder,
                IconSymbol = smartIcon,
                CustomIconPath = customIcon,
                SortOrder = targetIndex,
                IsRemovable = true
            };

            Shortcuts.Insert(targetIndex, item);
            ReindexSortOrders();
            PersistShortcuts();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (File.Exists(path))
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string appName = Path.GetFileNameWithoutExtension(path);

            if (ext == ".url")
            {
                string url = ParseUrlShortcut(path);
                AddWebLinkShortcut(appName, url, null, targetIndex);
                return;
            }

            string? iconPath = null;
            try
            {
                iconPath = IconExtractorService.ExtractAndCacheIcon(path);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "SidebarRailControl.AddAppAsShortcut.Icon");
            }

            string defaultSymbol = ext switch
            {
                ".exe" or ".lnk" => "AppGeneric24",
                ".pdf" or ".doc" or ".docx" or ".txt" or ".rtf" or ".md" => "Document24",
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" => "Image24",
                ".mp3" or ".wav" or ".flac" or ".m4a" => "MusicNote224",
                ".mp4" or ".mkv" or ".avi" or ".mov" => "Video24",
                ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "FolderZip24",
                _ => "Document24"
            };

            var shortcutItem = new SidebarShortcutItem
            {
                Title = appName,
                Target = path,
                TargetType = SidebarShortcutType.Application,
                IconSymbol = defaultSymbol,
                CustomIconPath = iconPath,
                SortOrder = targetIndex,
                IsRemovable = true
            };

            Shortcuts.Insert(targetIndex, shortcutItem);
            ReindexSortOrders();
            PersistShortcuts();
            ShortcutsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string? GetCustomFolderIcon(string folderPath)
    {
        try
        {
            string iniPath = Path.Combine(folderPath, "desktop.ini");
            if (File.Exists(iniPath))
            {
                return IconExtractorService.ExtractAndCacheIcon(folderPath);
            }

            string folderIco = Path.Combine(folderPath, "folder.ico");
            if (File.Exists(folderIco))
            {
                return IconExtractorService.ExtractAndCacheIcon(folderIco);
            }

            string iconIco = Path.Combine(folderPath, "icon.ico");
            if (File.Exists(iconIco))
            {
                return IconExtractorService.ExtractAndCacheIcon(iconIco);
            }
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "SidebarRailControl.GetCustomFolderIcon");
        }
        return null;
    }

    private static string ParseUrlShortcut(string urlFilePath)
    {
        try
        {
            foreach (var line in File.ReadAllLines(urlFilePath))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed.Substring(4).Trim();
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "SidebarRailControl.ParseUrlShortcut");
        }
        return urlFilePath;
    }

    private void OnShortcutsDragOver(object sender, DragEventArgs e)
    {
        bool isInternal = e.Data.GetDataPresent(ShortcutDataFormat);
        bool isFile = e.Data.GetDataPresent(DataFormats.FileDrop);
        bool isText = e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text);

        if (!isInternal && !isFile && !isText)
        {
            HideDragIndicator();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        Point mousePos = e.GetPosition(ShortcutsContainer);
        int targetIndex = -1;
        double targetY = 0;

        for (int i = 0; i < Shortcuts.Count; i++)
        {
            if (ShortcutsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container && container.IsVisible)
            {
                Point containerPos = container.TranslatePoint(new Point(0, 0), ShortcutsContainer);
                double top = containerPos.Y;
                double height = container.ActualHeight;
                double bottom = top + height;

                if (mousePos.Y >= top && mousePos.Y <= bottom)
                {
                    bool isTopHalf = mousePos.Y < (top + (height / 2.0));
                    if (isTopHalf)
                    {
                        targetIndex = i;
                        targetY = top - 1;
                    }
                    else
                    {
                        targetIndex = i + 1;
                        targetY = bottom - 1;
                    }
                    break;
                }
            }
        }

        if (targetIndex < 0 && Shortcuts.Count > 0)
        {
            if (ShortcutsItemsControl.ItemContainerGenerator.ContainerFromIndex(Shortcuts.Count - 1) is FrameworkElement lastContainer && lastContainer.IsVisible)
            {
                Point lastPos = lastContainer.TranslatePoint(new Point(0, lastContainer.ActualHeight), ShortcutsContainer);
                targetIndex = Shortcuts.Count;
                targetY = lastPos.Y + 1;
            }
        }
        else if (targetIndex < 0 && Shortcuts.Count == 0)
        {
            targetIndex = 0;
            targetY = 4;
        }

        if (isInternal)
        {
            var sourceItem = e.Data.GetData(ShortcutDataFormat) as SidebarShortcutItem;
            if (sourceItem != null)
            {
                int sourceIndex = Shortcuts.IndexOf(sourceItem);
                if (targetIndex == sourceIndex || targetIndex == sourceIndex + 1)
                {
                    HideDragIndicator();
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                    return;
                }
            }
        }

        _currentDropIndex = targetIndex;
        if (DragInsertionTransform != null && DragInsertionLine != null)
        {
            DragInsertionTransform.Y = Math.Max(0, targetY);
            DragInsertionLine.Visibility = Visibility.Visible;
        }

        e.Effects = isInternal ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnShortcutsDragLeave(object sender, DragEventArgs e)
    {
        Point p = e.GetPosition(ShortcutsScrollViewer);
        if (p.X < 0 || p.X >= ShortcutsScrollViewer.ActualWidth || p.Y < 0 || p.Y >= ShortcutsScrollViewer.ActualHeight)
        {
            HideDragIndicator();
        }
    }

    private void HideDragIndicator()
    {
        if (DragInsertionLine != null)
        {
            DragInsertionLine.Visibility = Visibility.Collapsed;
        }
        _currentDropIndex = -1;
    }

    private void OnShortcutsDrop(object sender, DragEventArgs e)
    {
        int targetIndex = _currentDropIndex;
        HideDragIndicator();

        if (e.Data.GetDataPresent(ShortcutDataFormat))
        {
            var sourceItem = e.Data.GetData(ShortcutDataFormat) as SidebarShortcutItem;
            if (sourceItem != null && targetIndex >= 0)
            {
                int oldIndex = Shortcuts.IndexOf(sourceItem);
                if (oldIndex >= 0 && targetIndex != oldIndex && targetIndex != oldIndex + 1)
                {
                    int newIndex = targetIndex;
                    if (oldIndex < newIndex)
                    {
                        newIndex--;
                    }
                    newIndex = Math.Clamp(newIndex, 0, Shortcuts.Count - 1);

                    if (oldIndex != newIndex)
                    {
                        Shortcuts.Move(oldIndex, newIndex);
                        ReindexSortOrders();
                        PersistShortcuts();
                        ShortcutsChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                int insertIndex = targetIndex >= 0 ? targetIndex : Shortcuts.Count;
                insertIndex = Math.Clamp(insertIndex, 0, Shortcuts.Count);

                for (int i = files.Length - 1; i >= 0; i--)
                {
                    AddPathAsShortcut(files[i], insertIndex);
                }
                e.Handled = true;
            }
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            string? text = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) as string;
            if (!string.IsNullOrWhiteSpace(text))
            {
                string trimmed = text.Trim();
                if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                {
                    int insertIndex = targetIndex >= 0 ? targetIndex : Shortcuts.Count;
                    insertIndex = Math.Clamp(insertIndex, 0, Shortcuts.Count);
                    AddWebLinkShortcut(string.Empty, trimmed, null, insertIndex);
                    e.Handled = true;
                }
            }
        }
    }

    public void AddWebLinkShortcut(string title, string url, string? iconPath, int? insertIndex = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        string normalized = WebFaviconService.NormalizeUrl(url);
        string resolvedTitle = !string.IsNullOrWhiteSpace(title) 
            ? title 
            : WebFaviconService.InferTitleFromUrl(normalized);

        int targetIndex = insertIndex.HasValue
            ? Math.Clamp(insertIndex.Value, 0, Shortcuts.Count)
            : Shortcuts.Count;

        var item = new SidebarShortcutItem
        {
            Title = resolvedTitle,
            Target = normalized,
            TargetType = SidebarShortcutType.WebUrl,
            IconSymbol = "Globe24",
            CustomIconPath = iconPath,
            SortOrder = targetIndex,
            IsRemovable = true
        };

        Shortcuts.Insert(targetIndex, item);
        ReindexSortOrders();
        PersistShortcuts();
        ShortcutsChanged?.Invoke(this, EventArgs.Empty);

        if (string.IsNullOrWhiteSpace(iconPath))
        {
            Task.Run(async () =>
            {
                string? fetched = await WebFaviconService.GetFaviconPathAsync(normalized);
                if (!string.IsNullOrWhiteSpace(fetched))
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        item.CustomIconPath = fetched;
                        PersistShortcuts();
                    });
                }
            }).FireAndForget("SidebarRailControl.ResolveWebShortcutFavicon");
        }
    }

    private void OnPowerContextMenuOpened(object sender, RoutedEventArgs e)
    {
        HibernateMenuItem.Visibility = PowerService.IsHibernateSupported() ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPowerClick(object sender, RoutedEventArgs e)
    {
        if (PowerButton.ContextMenu != null)
        {
            HibernateMenuItem.Visibility = PowerService.IsHibernateSupported() ? Visibility.Visible : Visibility.Collapsed;
            PowerButton.ContextMenu.PlacementTarget = PowerButton;
            PowerButton.ContextMenu.Placement = PlacementMode.Right;
            PowerButton.ContextMenu.IsOpen = true;
        }
    }

    private void OnHibernateClick(object sender, RoutedEventArgs e) => PowerService.ExecuteHibernateAsync().FireAndForget("SidebarRailControl.ExecuteHibernate");

    private void OnSleepClick(object sender, RoutedEventArgs e) => PowerService.ExecuteSleepAsync().FireAndForget("SidebarRailControl.ExecuteSleep");

    private void OnShutdownClick(object sender, RoutedEventArgs e) => PowerService.ExecuteShutdownAsync().FireAndForget("SidebarRailControl.ExecuteShutdown");

    private void OnRestartClick(object sender, RoutedEventArgs e) => PowerService.ExecuteRestartAsync().FireAndForget("SidebarRailControl.ExecuteRestart");

    private void OnLockClick(object sender, RoutedEventArgs e) => PowerService.ExecuteLockAsync().FireAndForget("SidebarRailControl.ExecuteLock");

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }
}
