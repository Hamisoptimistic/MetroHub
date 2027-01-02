using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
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

    public MetroTubeShellView()
    {
        InitializeComponent();

        _pageFactories = new(StringComparer.Ordinal)
        {
            ["home"] = static () => new MetroTubeHomeView(),
            ["albums"] = static () => new MetroTubePlaceholderPageView("albums", isSquare: true),
            ["playlists"] = static () => new MetroTubePlaceholderPageView("playlists", isSquare: false),
            ["podcasts"] = static () => new MetroTubePlaceholderPageView("podcasts", isSquare: true),
            ["channels"] = static () => new MetroTubePlaceholderPageView("channels", isSquare: false),
            [MetroTubeTopNav.SearchPageId] = static () => new MetroTubeSearchView()
        };

        _topNav = new MetroTubeTopNav(TopNavPivotIds);
        _topNav.PageSelected += NavigateTo;
        TopNavSlot.Content = _topNav;
        NavigateTo(TopNavPivotIds[0]);
    }

    public void NavigateTo(string pageId)
    {
        string key = pageId.ToLowerInvariant();
        if (!_pageCache.TryGetValue(key, out UIElement? view))
        {
            if (!_pageFactories.TryGetValue(key, out Func<UIElement>? factory))
            {
                return;
            }

            view = factory();
            _pageCache[key] = view;
        }

        _topNav.SetActivePage(key);
        MainContentSlot.Content = view;
    }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    public void Dispose()
    {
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
