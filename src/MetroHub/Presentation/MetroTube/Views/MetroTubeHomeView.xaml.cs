using System.Windows;
using System.Windows.Controls;

namespace MetroHub.Presentation.MetroTube.Views;

/// <summary>
/// Home view mold displaying the locked 4-row Video wall and asymmetric 2:3:4 Audio mosaic.
/// Populated procedurally from shared token styles to avoid repetitive XAML.
/// </summary>
public sealed partial class MetroTubeHomeView : UserControl
{
    private const int VideoRowCount = 4;
    private const int VideoTilesPerRow = 12;
    private const int TileGap = 8;
    private const double VideoTileWidth = 256;
    private const double VideoTileHeight = 144;
    private const double VideoHalfShift = 132;

    private const double AudioUnit = 36;
    private const int AudioGridRows = 6;

    // Exact 2:3:4 cluster coordinates: (ColOffset, Row, Span, ToneIndex 0=small, 1=medium, 2=hero).
    // Every cluster fills 6 rows exactly with 1:1 squares (80 / 124 / 168 px).
    private readonly record struct MosaicCell(int Col, int Row, int Span, int Tone);

    private static readonly (int WidthCols, MosaicCell[] Cells)[] AudioClusters =
    [
        // Block 1 (6w): Hero top-left + 2 smalls below + 3 smalls stacked right
        (6, [
            new(0, 0, 4, 2), new(0, 4, 2, 0), new(2, 4, 2, 0),
            new(4, 0, 2, 0), new(4, 2, 2, 0), new(4, 4, 2, 0)
        ]),
        // Block 2 (6w): Calm 2x2 Medium grid
        (6, [
            new(0, 0, 3, 1), new(3, 0, 3, 1),
            new(0, 3, 3, 1), new(3, 3, 3, 1)
        ]),
        // Block 3 (6w): 3 smalls top + 2 smalls left + Hero bottom-right
        (6, [
            new(0, 0, 2, 0), new(2, 0, 2, 0), new(4, 0, 2, 0),
            new(0, 2, 2, 0), new(0, 4, 2, 0), new(2, 2, 4, 2)
        ]),
        // Block 4 (4w): 2 smalls top + Hero bottom
        (4, [
            new(0, 0, 2, 0), new(2, 0, 2, 0),
            new(0, 2, 4, 2)
        ]),
        // Block 5 (6w): 3 smalls stacked left + Hero top-right + 2 smalls bottom-right
        (6, [
            new(0, 0, 2, 0), new(0, 2, 2, 0), new(0, 4, 2, 0),
            new(2, 0, 4, 2), new(2, 4, 2, 0), new(4, 4, 2, 0)
        ]),
        // Block 6 (6w): 2x2 Medium grid
        (6, [
            new(0, 0, 3, 1), new(3, 0, 3, 1),
            new(0, 3, 3, 1), new(3, 3, 3, 1)
        ])
    ];

    public MetroTubeHomeView()
    {
        InitializeComponent();
        BuildVideoPlaceholderWall();
        BuildAudioPlaceholderMosaic();
    }

    private void BuildVideoPlaceholderWall()
    {
        var tileStyle = (Style)FindResource("MetroTubePlaceholderTileStyle");
        var altStyle = (Style)FindResource("MetroTubePlaceholderAltTileStyle");

        for (int r = 0; r < VideoRowCount; r++)
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(
                    left: r % 2 == 1 ? VideoHalfShift : 0,
                    top: 0,
                    right: 0,
                    bottom: r < VideoRowCount - 1 ? TileGap : 0)
            };

            for (int c = 0; c < VideoTilesPerRow; c++)
            {
                rowPanel.Children.Add(new Border
                {
                    Style = (c + r) % 3 == 1 ? altStyle : tileStyle,
                    Width = VideoTileWidth,
                    Height = VideoTileHeight,
                    Margin = new Thickness(0, 0, c < VideoTilesPerRow - 1 ? TileGap : 0, 0)
                });
            }

            VideoRowsPanel.Children.Add(rowPanel);
        }
    }

    private void BuildAudioPlaceholderMosaic()
    {
        var tileStyle = (Style)FindResource("MetroTubePlaceholderTileStyle");
        var medStyle = (Style)FindResource("MetroTubePlaceholderAltTileStyle");
        var heroStyle = (Style)FindResource("MetroTubePlaceholderHeroTileStyle");

        int totalCols = 0;
        foreach (var cluster in AudioClusters) totalCols += cluster.WidthCols;

        // Track rows/cols with unit tracks + 8px gap tracks between them for exact 1:1 geometry.
        for (int r = 0; r < AudioGridRows; r++)
        {
            AudioMosaicGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(AudioUnit) });
            if (r < AudioGridRows - 1)
            {
                AudioMosaicGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TileGap) });
            }
        }

        for (int c = 0; c < totalCols; c++)
        {
            AudioMosaicGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AudioUnit) });
            if (c < totalCols - 1)
            {
                AudioMosaicGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TileGap) });
            }
        }

        int colCursor = 0;
        foreach (var (widthCols, cells) in AudioClusters)
        {
            foreach (MosaicCell cell in cells)
            {
                var tile = new Border
                {
                    Style = cell.Tone switch
                    {
                        2 => heroStyle,
                        1 => medStyle,
                        _ => tileStyle
                    }
                };

                Grid.SetColumn(tile, (colCursor + cell.Col) * 2);
                Grid.SetRow(tile, cell.Row * 2);
                Grid.SetColumnSpan(tile, cell.Span * 2 - 1);
                Grid.SetRowSpan(tile, cell.Span * 2 - 1);

                AudioMosaicGrid.Children.Add(tile);
            }

            colCursor += widthCols;
        }
    }
}
