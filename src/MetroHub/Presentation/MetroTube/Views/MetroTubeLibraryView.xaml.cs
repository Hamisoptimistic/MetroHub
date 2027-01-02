using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Media;
using MetroHub.Core.Services;
using MetroHub.Presentation.MetroTube.Controls;

namespace MetroHub.Presentation.MetroTube.Views;

internal sealed partial class LibraryCardItem : ObservableObject
{
    public required MetroTubeSavedItem Item { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required string Meta { get; init; }

    [ObservableProperty]
    private BitmapImage? _thumbnail;
}

/// <summary>
/// Single reusable grid view serving albums, playlists, podcasts, and channels.
/// Lazily marks dirty when hidden so inactive tabs never rebuild off-screen.
/// </summary>
public sealed partial class MetroTubeLibraryView : UserControl, IDisposable
{
    private readonly MetroTubeCollectionKind _kind;
    private readonly string _tabTitle;
    private readonly ObservableCollection<LibraryCardItem> _cards = [];
    private CancellationTokenSource? _thumbCts;
    private bool _isDirty = true;

    public event Action<MetroTubeSavedItem>? ItemOpened;

    public MetroTubeLibraryView(MetroTubeCollectionKind kind, string tabTitle)
    {
        InitializeComponent();
        _kind = kind;
        _tabTitle = tabTitle.ToLowerInvariant();
        TitleText.Text = _tabTitle;
        CardsItemsControl.ItemsSource = _cards;

        MetroTubeLibraryStore.Instance.Changed += OnStoreChanged;
        IsVisibleChanged += OnVisibleChanged;
    }

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(() =>
        {
            _isDirty = true;
            if (IsVisible) Refresh();
        }).FireAndForget("MetroTubeLibraryView.StoreChanged");
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && _isDirty) Refresh();
    }

    private void Refresh()
    {
        _isDirty = false;
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();

        var items = MetroTubeLibraryStore.Instance.GetByKind(_kind);
        CountText.Text = items.Count == 0 ? string.Empty : $"{items.Count} saved";
        EmptyText.Text = $"nothing in {_tabTitle} yet — open \u22ee on any item in search";
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _cards.Clear();
        foreach (MetroTubeSavedItem item in items)
        {
            bool sq = _kind is MetroTubeCollectionKind.Album or MetroTubeCollectionKind.Podcast || item.IsLocal || item.IsSquareArt;
            string meta = item.IsLocal
                ? $"local playlist · {item.Items?.Count ?? 0} items"
                : string.IsNullOrWhiteSpace(item.Creator)
                    ? item.MetaLine ?? item.Source
                    : string.IsNullOrWhiteSpace(item.MetaLine) ? item.Creator : $"{item.Creator} · {item.MetaLine}";

            _cards.Add(new LibraryCardItem { Item = item, Width = sq ? 168 : 256, Height = sq ? 168 : 144, Meta = meta });
        }

        MetroTubeThumbnails.LoadAsync(_cards, c => c.Item.ThumbnailUrl, (c, bmp) => c.Thumbnail = bmp, _thumbCts.Token)
            .FireAndForget("MetroTubeLibraryView.LoadThumbs");
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryCardItem card }) ItemOpened?.Invoke(card.Item);
    }

    private void OnCardRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryCardItem card } el)
        {
            el.ContextMenu = MetroTubeRowMenu.BuildForContainer(card.Item, onOpen: opened => ItemOpened?.Invoke(opened));
        }
    }

    public void Dispose()
    {
        MetroTubeLibraryStore.Instance.Changed -= OnStoreChanged;
        IsVisibleChanged -= OnVisibleChanged;
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;
    }
}
