using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MetroHub.Core.Media;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controls;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBox = System.Windows.Controls.TextBox;

namespace MetroHub.Presentation.MetroTube.Controls;

/// <summary>
/// Single shared Fluent ContextMenu builder for MetroTube rows and library cards.
/// </summary>
internal static class MetroTubeRowMenu
{
    public static ContextMenu BuildForTrack(MetroTubeSavedTrack track, string? insideLocalPlaylistId = null)
    {
        var menu = new ContextMenu();
        if (!string.IsNullOrWhiteSpace(insideLocalPlaylistId))
        {
            menu.Items.Add(ActionItem("Remove from playlist", SymbolRegular.Delete24,
                () => MetroTubeLibraryStore.Instance.RemoveTrackFromPlaylist(insideLocalPlaylistId, track.Url)));
        }
        else
        {
            var addSub = new MenuItem { Header = "Add to playlist", Icon = Icon(SymbolRegular.Add24) };
            PopulatePlaylistSubmenu(addSub, track, () => menu.IsOpen = false);
            menu.Items.Add(addSub);
        }

        AddLinkItems(menu, track.Url);
        return menu;
    }

    public static ContextMenu BuildForContainer(MetroTubeSavedItem container, Action<MetroTubeSavedItem>? onOpen = null)
    {
        var menu = new ContextMenu();
        if (onOpen is not null)
        {
            menu.Items.Add(ActionItem("Open", SymbolRegular.FolderOpen24, () => onOpen(container)));
        }

        if (container.IsLocal)
        {
            menu.Items.Add(ActionItem("Delete playlist", SymbolRegular.Delete24,
                () => MetroTubeLibraryStore.Instance.RemoveById(container.Id)));
        }
        else if (!string.IsNullOrWhiteSpace(container.Url))
        {
            bool saved = MetroTubeLibraryStore.Instance.ContainsContainer(container.Url);
            menu.Items.Add(ActionItem(FormatSaveLabel(container.Kind, saved),
                saved ? SymbolRegular.Checkmark24 : SymbolRegular.Add24,
                () => MetroTubeLibraryStore.Instance.ToggleContainer(container)));
        }

        if (!string.IsNullOrWhiteSpace(container.Url))
        {
            AddLinkItems(menu, container.Url);
        }

        return menu;
    }

    public static void OpenAt(FrameworkElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    public static string FormatSaveLabel(MetroTubeCollectionKind kind, bool isSaved) => kind switch
    {
        MetroTubeCollectionKind.Podcast => isSaved ? "Unfollow podcast" : "Follow podcast",
        MetroTubeCollectionKind.Channel => isSaved ? "Unfollow channel" : "Follow channel",
        MetroTubeCollectionKind.Album => isSaved ? "Remove from albums" : "Save to albums",
        _ => isSaved ? "Remove from playlists" : "Save to playlists"
    };

    private static void PopulatePlaylistSubmenu(MenuItem parent, MetroTubeSavedTrack track, Action closeRoot)
    {
        // Read playlists once (no redundant per-playlist lock + clone loop).
        foreach (MetroTubeSavedItem pl in MetroTubeLibraryStore.Instance.GetLocalPlaylists())
        {
            bool exists = pl.Items?.Any(t => string.Equals(t.Url, track.Url, StringComparison.OrdinalIgnoreCase)) == true;
            var entry = new MenuItem
            {
                Header = pl.Title,
                IsChecked = exists,
                Icon = exists ? Icon(SymbolRegular.Checkmark24, 14) : null
            };
            entry.Click += (_, _) => MetroTubeLibraryStore.Instance.ToggleTrackInPlaylist(pl.Id, track);
            parent.Items.Add(entry);
        }

        if (parent.Items.Count > 0) parent.Items.Add(new Separator());

        var input = new TextBox { Width = 140, FontSize = 12, Padding = new Thickness(6, 4, 6, 4), VerticalContentAlignment = VerticalAlignment.Center };
        input.SetValue(InputHelper.PlaceholderProperty, "new playlist...");

        var addBtn = new Button { Content = "add", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Cursor = Cursors.Hand };
        void Create()
        {
            string name = input.Text.Trim();
            if (name.Length == 0) return;
            MetroTubeLibraryStore.Instance.CreateLocalPlaylist(name, track);
            closeRoot();
        }

        addBtn.Click += (_, _) => Create();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Create(); e.Handled = true; } };

        parent.Items.Add(new MenuItem
        {
            Header = new StackPanel { Orientation = Orientation.Horizontal, Children = { input, addBtn } },
            StaysOpenOnClick = true
        });
    }

    private static void AddLinkItems(ContextMenu menu, string url)
    {
        menu.Items.Add(new Separator());
        menu.Items.Add(ActionItem("Copy link", SymbolRegular.Copy24,
            () => Safe.Try(() => Clipboard.SetText(url), "MetroTubeRowMenu.CopyLink")));
        menu.Items.Add(ActionItem("Open in browser", SymbolRegular.Open24,
            () => Safe.Try(() => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), "MetroTubeRowMenu.OpenBrowser")));
    }

    private static MenuItem ActionItem(string header, SymbolRegular symbol, Action onClick)
    {
        var item = new MenuItem { Header = header, Icon = Icon(symbol) };
        item.Click += (_, _) => onClick();
        return item;
    }

    private static SymbolIcon Icon(SymbolRegular symbol, double size = 15) => new() { Symbol = symbol, FontSize = size };
}
