using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace MetroHub.Presentation.MetroTube.Controls;

/// <summary>
/// Locked 1B+2A TopNavSlot bar using native RadioButton state for zero visual-tree traversal.
/// </summary>
public sealed partial class MetroTubeTopNav : UserControl
{
    public const string SearchPageId = "search";

    private readonly Dictionary<string, RadioButton> _tabs = new(StringComparer.Ordinal);
    private bool _suppressEvent;

    public event Action<string>? PageSelected;

    public MetroTubeTopNav(IReadOnlyList<string> pivotIds)
    {
        InitializeComponent();

        var tabStyle = (Style)FindResource("MetroTubePivotTabStyle");
        SearchToggle.Tag = SearchPageId;
        _tabs[SearchPageId] = SearchToggle;

        foreach (string rawId in pivotIds)
        {
            string id = rawId.ToLowerInvariant();
            var tab = new RadioButton
            {
                Style = tabStyle,
                GroupName = "MetroTubeTopNav",
                Content = id,
                Tag = id,
                Margin = new Thickness(0, 0, 24, 0)
            };
            tab.Checked += OnTabChecked;
            _tabs[id] = tab;
            PivotsPanel.Children.Add(tab);
        }
    }

    public void SetActivePage(string pageId)
    {
        if (!_tabs.TryGetValue(pageId.ToLowerInvariant(), out RadioButton? tab)) return;
        _suppressEvent = true;
        try
        {
            tab.IsChecked = true;
        }
        finally
        {
            _suppressEvent = false;
        }
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvent || sender is not RadioButton { Tag: string pageId }) return;
        PageSelected?.Invoke(pageId);
    }
}
