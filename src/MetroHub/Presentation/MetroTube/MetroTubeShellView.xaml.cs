using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using MetroHub.Core.Media;
using MetroHub.Presentation.MetroTube.Controls;
using MetroHub.Presentation.MetroTube.Views;

namespace MetroHub.Presentation.MetroTube;

/// <summary>
/// Standalone pitch-black MetroTube shell hosting replaceable TopNav, MainContent, and BottomBar slots.
/// </summary>
public sealed partial class MetroTubeShellView : UserControl, IDisposable
{
    private static readonly string[] TopNavPivotIds =
    [
        "home",
        "albums",
        "playlists",
        "podcasts",
        "channels"
    ];

    private readonly MetroTubeTopNav _topNav;
    private readonly Dictionary<string, UIElement> _pageCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<UIElement>> _pageFactories;
    private MetroTubeCollectionView? _activeDetailView;
    private string _currentPageId = TopNavPivotIds[0];

    public MetroTubeShellView()
    {
        InitializeComponent();

        _pageFactories = new(StringComparer.Ordinal)
        {
            ["home"] = static () => new MetroTubeHomeView(),
            ["albums"] = () => CreateLibraryView(MetroTubeCollectionKind.Album, "albums"),
            ["playlists"] = () => CreateLibraryView(MetroTubeCollectionKind.Playlist, "playlists"),
            ["podcasts"] = () => CreateLibraryView(MetroTubeCollectionKind.Podcast, "podcasts"),
            ["channels"] = () => CreateLibraryView(MetroTubeCollectionKind.Channel, "channels"),
            [MetroTubeTopNav.SearchPageId] = CreateSearchView
        };

        _topNav = new MetroTubeTopNav(TopNavPivotIds);
        _topNav.PageSelected += NavigateTo;
        TopNavSlot.Content = _topNav;
        NavigateTo(TopNavPivotIds[0]);
    }

    public void NavigateTo(string pageId)
    {
        string key = pageId.ToLowerInvariant();
        DisposeDetailView();

        if (!_pageCache.TryGetValue(key, out UIElement? view))
        {
            if (!_pageFactories.TryGetValue(key, out Func<UIElement>? factory))
            {
                return;
            }

            view = factory();
            _pageCache[key] = view;
        }

        _currentPageId = key;
        _topNav.SetActivePage(key);
        MainContentSlot.Content = view;
    }

    private void OpenCollection(MetroTubeSavedItem item, string returnTab)
    {
        DisposeDetailView();
        var detail = new MetroTubeCollectionView(item, returnTab);
        detail.BackRequested += () => NavigateTo(returnTab);
        _activeDetailView = detail;
        MainContentSlot.Content = detail;
    }

    private MetroTubeLibraryView CreateLibraryView(MetroTubeCollectionKind kind, string title)
    {
        var view = new MetroTubeLibraryView(kind, title);
        view.ItemOpened += item => OpenCollection(item, title);
        return view;
    }

    private MetroTubeSearchView CreateSearchView()
    {
        var view = new MetroTubeSearchView();
        view.ContainerOpened += item => OpenCollection(item, _currentPageId);
        return view;
    }

    private void DisposeDetailView()
    {
        if (_activeDetailView is not null)
        {
            _activeDetailView.Dispose();
            _activeDetailView = null;
        }
    }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    public void Dispose()
    {
        _topNav.PageSelected -= NavigateTo;
        DisposeDetailView();
        foreach (UIElement view in _pageCache.Values)
        {
            if (view is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        _pageCache.Clear();
    }
}
