using System.Windows;
using System.Windows.Controls;

namespace MetroHub.Presentation.MetroTube.Views;

/// <summary>
/// Reusable empty page shell shared by upcoming MetroTube tabs until each gets its dedicated view.
/// </summary>
public sealed partial class MetroTubePlaceholderPageView : UserControl
{
    public MetroTubePlaceholderPageView(string title, bool isSquare)
    {
        InitializeComponent();
        TitleText.Text = title.ToLowerInvariant();

        var tileStyle = (Style)FindResource("MetroTubePlaceholderTileStyle");
        double width = isSquare ? 168 : 256;
        double height = isSquare ? 168 : 144;
        int count = isSquare ? 12 : 8;

        for (int i = 0; i < count; i++)
        {
            PlaceholderGrid.Children.Add(new Border
            {
                Style = tileStyle,
                Width = width,
                Height = height,
                Margin = new Thickness(0, 0, 8, 8)
            });
        }
    }
}
