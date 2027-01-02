using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

public enum MetroTubeCollectionKind { Album, Playlist, Podcast, Channel }

public sealed record MetroTubeSavedTrack(
    string Url,
    string Title,
    string Source,
    string? ThumbnailUrl = null,
    string? Creator = null,
    string? MetaLine = null,
    string? Duration = null,
    bool IsLive = false,
    bool IsSquareArt = false);

public sealed record MetroTubeSavedItem(
    string Id,
    string Title,
    MetroTubeCollectionKind Kind,
    string Source,
    string? Url = null,
    string? ThumbnailUrl = null,
    string? Creator = null,
    string? MetaLine = null,
    long? PodcastCollectionId = null,
    bool IsSquareArt = false,
    bool IsLocal = false,
    List<MetroTubeSavedTrack>? Items = null,
    DateTimeOffset AddedAtUtc = default);

/// <summary>
/// Small atomic JSON store for MetroTube saved collections (pointers) and local custom playlists.
/// </summary>
public sealed class MetroTubeLibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Lazy<MetroTubeLibraryStore> _instance = new(() => new MetroTubeLibraryStore());
    public static MetroTubeLibraryStore Instance => _instance.Value;

    private readonly string _filePath;
    private readonly Lock _gate = new();
    private List<MetroTubeSavedItem> _items = [];
    private bool _loaded;

    public event Action? Changed;

    public MetroTubeLibraryStore(string? filePath = null) =>
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppPaths.AppDataDir, "metrotube_library.json")
            : filePath;

    public IReadOnlyList<MetroTubeSavedItem> GetByKind(MetroTubeCollectionKind kind) => Read(() =>
        _items.Where(x => x.Kind == kind)
            .OrderByDescending(x => x.IsLocal)
            .ThenByDescending(x => x.AddedAtUtc)
            .Select(CloneItem)
            .ToList());

    public IReadOnlyList<MetroTubeSavedItem> GetLocalPlaylists() => Read(() =>
        _items.Where(x => x.IsLocal && x.Kind == MetroTubeCollectionKind.Playlist)
            .OrderByDescending(x => x.AddedAtUtc)
            .Select(CloneItem)
            .ToList());

    public MetroTubeSavedItem? GetById(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : Read(() =>
            _items.FirstOrDefault(x => IdEquals(x.Id, id)) is { } found ? CloneItem(found) : null);

    public bool ContainsContainer(string? url) =>
        !string.IsNullOrWhiteSpace(url) && Read(() => _items.Any(x => !x.IsLocal && IdEquals(x.Url, url)));

    public bool IsTrackInPlaylist(string playlistId, string? trackUrl) =>
        !string.IsNullOrWhiteSpace(playlistId) && !string.IsNullOrWhiteSpace(trackUrl) && Read(() =>
            _items.FirstOrDefault(x => x.IsLocal && IdEquals(x.Id, playlistId))?.Items?.Any(t => IdEquals(t.Url, trackUrl)) == true);

    public bool ToggleContainer(MetroTubeSavedItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Url)) return false;

        return Mutate(() =>
        {
            int idx = _items.FindIndex(x => !x.IsLocal && IdEquals(x.Url, item.Url));
            if (idx >= 0)
            {
                _items.RemoveAt(idx);
                return (false, true);
            }

            _items.Add(item with
            {
                Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N")[..12] : item.Id,
                IsLocal = false,
                Items = null,
                AddedAtUtc = DateTimeOffset.UtcNow
            });
            return (true, true);
        });
    }

    public void RemoveById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        Mutate(() =>
        {
            bool removed = _items.RemoveAll(x => IdEquals(x.Id, id)) > 0;
            return (removed, removed);
        });
    }

    public MetroTubeSavedItem CreateLocalPlaylist(string name, MetroTubeSavedTrack? initialTrack = null)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) throw new ArgumentException("Playlist name cannot be empty.", nameof(name));

        var playlist = new MetroTubeSavedItem(
            Id: "local-" + Guid.NewGuid().ToString("N")[..12],
            Title: trimmed.ToLowerInvariant(),
            Kind: MetroTubeCollectionKind.Playlist,
            Source: "local",
            ThumbnailUrl: initialTrack?.ThumbnailUrl,
            IsSquareArt: true,
            IsLocal: true,
            Items: initialTrack is not null && !string.IsNullOrWhiteSpace(initialTrack.Url) ? [initialTrack] : [],
            AddedAtUtc: DateTimeOffset.UtcNow);

        return Mutate(() =>
        {
            _items.Add(playlist);
            return (CloneItem(playlist), true);
        });
    }

    public bool ToggleTrackInPlaylist(string playlistId, MetroTubeSavedTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (string.IsNullOrWhiteSpace(playlistId) || string.IsNullOrWhiteSpace(track.Url)) return false;

        return Mutate(() =>
        {
            int idx = _items.FindIndex(x => x.IsLocal && IdEquals(x.Id, playlistId));
            if (idx < 0) return (false, false);

            var playlist = _items[idx];
            var tracks = playlist.Items is null ? new List<MetroTubeSavedTrack>() : [.. playlist.Items];
            int tIdx = tracks.FindIndex(t => IdEquals(t.Url, track.Url));
            bool added = tIdx < 0;
            if (added) tracks.Add(track);
            else tracks.RemoveAt(tIdx);

            _items[idx] = playlist with
            {
                Items = tracks,
                ThumbnailUrl = string.IsNullOrWhiteSpace(playlist.ThumbnailUrl) && tracks.Count > 0
                    ? tracks[0].ThumbnailUrl
                    : playlist.ThumbnailUrl
            };
            return (added, true);
        });
    }

    public bool RemoveTrackFromPlaylist(string playlistId, string trackUrl)
    {
        if (string.IsNullOrWhiteSpace(playlistId) || string.IsNullOrWhiteSpace(trackUrl)) return false;

        return Mutate(() =>
        {
            int idx = _items.FindIndex(x => x.IsLocal && IdEquals(x.Id, playlistId));
            if (idx < 0 || _items[idx].Items is null) return (false, false);

            var tracks = _items[idx].Items!.Where(t => !IdEquals(t.Url, trackUrl)).ToList();
            if (tracks.Count == _items[idx].Items!.Count) return (false, false);

            _items[idx] = _items[idx] with { Items = tracks };
            return (true, true);
        });
    }

    public static MetroTubeCollectionKind? MapFilterToKind(OnlineVideoSearchFilter filter) => filter switch
    {
        OnlineVideoSearchFilter.Albums => MetroTubeCollectionKind.Album,
        OnlineVideoSearchFilter.Playlists => MetroTubeCollectionKind.Playlist,
        OnlineVideoSearchFilter.Shows => MetroTubeCollectionKind.Podcast,
        OnlineVideoSearchFilter.Channels or OnlineVideoSearchFilter.Artists => MetroTubeCollectionKind.Channel,
        _ => null
    };

    private T Read<T>(Func<T> action)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return action();
        }
    }

    private T Mutate<T>(Func<(T Result, bool Dirty)> action)
    {
        T result;
        bool dirty;
        lock (_gate)
        {
            EnsureLoadedLocked();
            (result, dirty) = action();
            if (dirty) SaveLocked();
        }

        if (dirty) Changed?.Invoke();
        return result;
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_filePath))
                _items = JsonSerializer.Deserialize<List<MetroTubeSavedItem>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MetroTubeLibraryStore.Load");
            _items = [];
        }
    }

    private void SaveLocked()
    {
        string tmp = _filePath + ".tmp";
        try
        {
            if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOptions));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "MetroTubeLibraryStore.Save");
            Safe.Try(() => { if (File.Exists(tmp)) File.Delete(tmp); }, "MetroTubeLibraryStore.CleanupTmp");
        }
    }

    private static bool IdEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static MetroTubeSavedItem CloneItem(MetroTubeSavedItem item) =>
        item.Items is null ? item : item with { Items = [.. item.Items] };
}
