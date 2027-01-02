using System;
using System.IO;
using MetroHub.Core.Media;
using Xunit;

namespace MetroHub.Tests.MetroTube;

public sealed class MetroTubeLibraryStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storePath;

    public MetroTubeLibraryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MetroTubeLibraryTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "metrotube_library.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ToggleContainer_SavesAndPersistsPointerWithoutItems_ThenRemoves()
    {
        var store = new MetroTubeLibraryStore(_storePath);
        var show = new MetroTubeSavedItem(
            Id: "pod-1",
            Title: "Plato Classics Podcast",
            Kind: MetroTubeCollectionKind.Podcast,
            Source: "podcasts",
            Url: "https://podcasts.apple.com/podcast/id123",
            Creator: "Plato Classics",
            MetaLine: "167 eps",
            PodcastCollectionId: 123,
            IsSquareArt: true,
            Items: [new MetroTubeSavedTrack("https://example.com/ep1", "Ep 1", "podcasts")]);

        bool saved = store.ToggleContainer(show);
        Assert.True(saved);
        Assert.True(store.ContainsContainer(show.Url));

        var reloaded = new MetroTubeLibraryStore(_storePath);
        var podcasts = reloaded.GetByKind(MetroTubeCollectionKind.Podcast);
        Assert.Single(podcasts);
        Assert.Equal("Plato Classics Podcast", podcasts[0].Title);
        Assert.Null(podcasts[0].Items);

        bool savedAfterSecondToggle = reloaded.ToggleContainer(show);
        Assert.False(savedAfterSecondToggle);
        Assert.Empty(new MetroTubeLibraryStore(_storePath).GetByKind(MetroTubeCollectionKind.Podcast));
    }

    [Fact]
    public void LocalPlaylist_CreateToggleAndRemoveTracks_PersistsAcrossReload()
    {
        var store = new MetroTubeLibraryStore(_storePath);
        var track = new MetroTubeSavedTrack("https://youtube.com/watch?v=abc", "Meltphace 6", "youtube music", Duration: "6:25", IsSquareArt: true);

        MetroTubeSavedItem playlist = store.CreateLocalPlaylist("Late Night", track);
        Assert.True(playlist.IsLocal);
        Assert.Equal("late night", playlist.Title);
        Assert.True(store.IsTrackInPlaylist(playlist.Id, track.Url));

        var reloaded = new MetroTubeLibraryStore(_storePath);
        Assert.Single(reloaded.GetLocalPlaylists());
        Assert.True(reloaded.IsTrackInPlaylist(playlist.Id, track.Url));

        Assert.False(reloaded.ToggleTrackInPlaylist(playlist.Id, track));
        Assert.False(reloaded.IsTrackInPlaylist(playlist.Id, track.Url));

        Assert.True(reloaded.ToggleTrackInPlaylist(playlist.Id, track));
        Assert.True(reloaded.RemoveTrackFromPlaylist(playlist.Id, track.Url));
        Assert.False(new MetroTubeLibraryStore(_storePath).IsTrackInPlaylist(playlist.Id, track.Url));
    }
}
