using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MetroHub.Core.Media;
using MetroHub.Core.Services;
using MetroHub.Presentation.MetroTube.Controls;

namespace MetroHub.Presentation.MetroTube.Views;

internal sealed partial class CollectionRowItem : ObservableObject
{
    public required MetroTubeSavedTrack Track { get; init; }
    public string Title => Track.Title;
    public string? Channel => Track.Creator;
    public string? MetaLine => Track.MetaLine;
    public string? Duration => Track.Duration;
    public bool IsLive => Track.IsLive;
    public bool IsSquareArt => Track.IsSquareArt;
    public bool HasChannel => !string.IsNullOrWhiteSpace(Channel);
    public bool HasMetaLine => !string.IsNullOrWhiteSpace(MetaLine);
    public bool HasDuration => !IsLive && !string.IsNullOrWhiteSpace(Duration);

    [ObservableProperty]
    private BitmapImage? _thumbnail;
}

/// <summary>
/// Shared hero + compact row detail view for both online containers and local custom playlists.
/// </summary>
public sealed partial class MetroTubeCollectionView : UserControl, IDisposable
{
    private readonly MetroTubeSavedItem _item;
    private readonly ObservableCollection<CollectionRowItem> _rows = [];
    private readonly CancellationTokenSource _cts = new();
    private Func<CancellationToken, Task<PagedSearchResults>>? _loadMore;
    private bool _isLoadingMore;

    public event Action? BackRequested;

    public MetroTubeCollectionView(MetroTubeSavedItem item, string returnTab)
    {
        InitializeComponent();
        _item = item;
        ItemsListBox.ItemsSource = _rows;
        BackText.Text = $"\u2190 back to {returnTab}";

        HeroArtBorder.Width = item.IsSquareArt ? 168 : 256;
        HeroArtBorder.Height = item.IsSquareArt ? 168 : 144;
        TitleText.Text = item.Title;
        KickerText.Text = item.IsLocal ? "local playlist" : $"{item.Kind.ToString().ToLowerInvariant()} · {item.Source}";
        MetaText.Text = string.IsNullOrWhiteSpace(item.Creator) ? item.MetaLine ?? string.Empty
            : string.IsNullOrWhiteSpace(item.MetaLine) ? item.Creator : $"{item.Creator} · {item.MetaLine}";

        MetroTubeLibraryStore.Instance.Changed += OnStoreChanged;
        if (item.IsLocal)
        {
            SaveButton.Visibility = Visibility.Collapsed;
            LoadLocalItems();
        }
        else
        {
            UpdateSaveButton();
            LoadOnlineItemsAsync().FireAndForget("MetroTubeCollectionView.LoadOnline");
        }

        if (!string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            MetroTubeThumbnails.LoadAsync([item], x => x.ThumbnailUrl, (_, bmp) => HeroImage.Source = bmp, _cts.Token)
                .FireAndForget("MetroTubeCollectionView.LoadHero");
        }
    }

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_item.IsLocal) LoadLocalItems();
            else UpdateSaveButton();
        }).FireAndForget("MetroTubeCollectionView.StoreChanged");
    }

    private void LoadLocalItems()
    {
        var tracks = (MetroTubeLibraryStore.Instance.GetById(_item.Id) ?? _item).Items ?? [];
        _rows.Clear();
        MetaText.Text = $"{tracks.Count} saved items";
        foreach (MetroTubeSavedTrack t in tracks) _rows.Add(new CollectionRowItem { Track = t });

        EmptyText.Text = "empty playlist — open \u22ee on any item in search to add";
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MetroTubeThumbnails.LoadAsync(_rows, r => r.Track.ThumbnailUrl, (r, bmp) => r.Thumbnail = bmp, _cts.Token)
            .FireAndForget("MetroTubeCollectionView.LocalThumbs");
    }

    private async Task LoadOnlineItemsAsync()
    {
        SkeletonList.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            IReadOnlyList<OnlineVideoSearchResult> fetched;
            if (_item.PodcastCollectionId is > 0)
            {
                fetched = await OnlineVideoResolver.Instance.LookupPodcastEpisodesAsync(_item.PodcastCollectionId.Value, _cts.Token).ConfigureAwait(true);
            }
            else if (!string.IsNullOrWhiteSpace(_item.Url))
            {
                PagedSearchResults page = await OnlineVideoResolver.Instance.LookupBrowsePageAsync(_item.Url, _cts.Token).ConfigureAwait(true);
                _loadMore = page.LoadMore;
                fetched = page.Items;
            }
            else
            {
                fetched = [];
            }

            if (_cts.IsCancellationRequested) return;
            var added = AppendResults(fetched);
            EmptyText.Text = "no items found";
            EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MetroTubeThumbnails.LoadAsync(added, r => r.Track.ThumbnailUrl, (r, bmp) => r.Thumbnail = bmp, _cts.Token)
                .FireAndForget("MetroTubeCollectionView.RowThumbs");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmptyText.Text = OnlineVideoResolver.FormatResolveError(ex).ToLowerInvariant();
            EmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            SkeletonList.Visibility = Visibility.Collapsed;
        }
    }

    private async Task LoadMoreAsync()
    {
        if (_isLoadingMore || _loadMore is null || _cts.IsCancellationRequested) return;
        _isLoadingMore = true;
        try
        {
            PagedSearchResults next = await _loadMore(_cts.Token).ConfigureAwait(true);
            if (_cts.IsCancellationRequested) return;
            _loadMore = next.LoadMore;
            var added = AppendResults(next.Items);
            MetroTubeThumbnails.LoadAsync(added, r => r.Track.ThumbnailUrl, (r, bmp) => r.Thumbnail = bmp, _cts.Token)
                .FireAndForget("MetroTubeCollectionView.MoreThumbs");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Safe.Log(ex, "MetroTubeCollectionView.LoadMore"); }
        finally { _isLoadingMore = false; }
    }

    private List<CollectionRowItem> AppendResults(IReadOnlyList<OnlineVideoSearchResult> items)
    {
        var added = new List<CollectionRowItem>(items.Count);
        foreach (OnlineVideoSearchResult r in items)
        {
            if (string.IsNullOrWhiteSpace(r.Url)) continue;
            var row = new CollectionRowItem
            {
                Track = new MetroTubeSavedTrack(
                    r.Url, string.IsNullOrWhiteSpace(r.Title) ? r.Url : r.Title, _item.Source,
                    r.ThumbnailUrl, r.Channel ?? _item.Creator, r.ViewCount ?? r.UploadedAgo,
                    r.Duration, r.IsLive, _item.IsSquareArt || r.IsAudioOnly)
            };
            _rows.Add(row);
            added.Add(row);
        }
        return added;
    }

    private void UpdateSaveButton() =>
        SaveButton.Content = MetroTubeRowMenu.FormatSaveLabel(_item.Kind, MetroTubeLibraryStore.Instance.ContainsContainer(_item.Url)).ToLowerInvariant();

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnHeroSaveClick(object sender, RoutedEventArgs e) => MetroTubeLibraryStore.Instance.ToggleContainer(_item);

    private void OnRowMenuRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: CollectionRowItem row } anchor) return;
        ContextMenu menu = MetroTubeRowMenu.BuildForTrack(row.Track, _item.IsLocal ? _item.Id : null);
        if (anchor is Button) MetroTubeRowMenu.OpenAt(anchor, menu);
        else anchor.ContextMenu = menu;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0 || _item.IsLocal) return;
        if (ContentScroll.ScrollableHeight > 0 && ContentScroll.VerticalOffset >= ContentScroll.ScrollableHeight - 200)
        {
            LoadMoreAsync().FireAndForget("MetroTubeCollectionView.InfiniteScroll");
        }
    }

    public void Dispose()
    {
        MetroTubeLibraryStore.Instance.Changed -= OnStoreChanged;
        _cts.Cancel();
        _cts.Dispose();
    }
}
