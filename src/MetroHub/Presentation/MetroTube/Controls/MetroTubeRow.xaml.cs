using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MetroHub.Presentation.MetroTube.Controls;

/// <summary>
/// Shared compact horizontal row raising bubbling MenuRequested on ⋮ click or right-click.
/// </summary>
public sealed partial class MetroTubeRow : UserControl
{
    public static readonly RoutedEvent MenuRequestedEvent =
        EventManager.RegisterRoutedEvent("MenuRequested", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(MetroTubeRow));

    public MetroTubeRow() => InitializeComponent();

    public static void AddMenuRequestedHandler(DependencyObject d, RoutedEventHandler handler)
    {
        if (d is UIElement el) el.AddHandler(MenuRequestedEvent, handler);
    }

    public static void RemoveMenuRequestedHandler(DependencyObject d, RoutedEventHandler handler)
    {
        if (d is UIElement el) el.RemoveHandler(MenuRequestedEvent, handler);
    }

    private void OnMoreButtonClick(object sender, RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, MoreButton));
        e.Handled = true;
    }

    private void OnRowRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, RowRoot));
    }
}
