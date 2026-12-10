using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MetroHub.Core.Services;

public readonly record struct SlideshowRequest(
    string? FolderPath,
    bool IncludeSubfolders,
    int IntervalMinutes,
    bool Shuffle,
    string? CurrentPath,
    DateTime? LastChangedUtc);

public readonly record struct SlideshowResolution(string? FilePath, bool StateChanged);

/// <summary>
/// Scans a picture folder off-UI and steps through images in shuffled (no-repeat) or alphabetical order.
/// </summary>
public sealed class WallpaperSlideshowService
{
    public static WallpaperSlideshowService Instance { get; } = new();

    private readonly Lock _sync = new();
    private readonly Random _random;
    private string? _cachedFolder;
    private bool _cachedSubfolders;
    private bool _cachedShuffle;
    private List<string> _queue = [];
    private int _queueIndex;

    public WallpaperSlideshowService(Random? random = null) => _random = random ?? Random.Shared;

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        ReadOnlySpan<char> ext = Path.GetExtension(path.AsSpan());
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _cachedFolder = null;
            _queue = [];
            _queueIndex = 0;
        }
    }

    public Task<SlideshowResolution> ResolveSlideAsync(
        SlideshowRequest request,
        DateTime utcNow,
        bool forceAdvance = false,
        CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return ResolveSlide(request, utcNow, forceAdvance, ct);
        }, ct);

    internal SlideshowResolution ResolveSlide(
        SlideshowRequest request,
        DateTime utcNow,
        bool forceAdvance = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.FolderPath) || !Directory.Exists(request.FolderPath))
        {
            Invalidate();
            return new SlideshowResolution(null, !string.IsNullOrEmpty(request.CurrentPath) || request.LastChangedUtc.HasValue);
        }

        string folder = NormalizeDir(request.FolderPath);
        TimeSpan interval = TimeSpan.FromMinutes(Math.Max(1, request.IntervalMinutes));

        bool currentValid = !string.IsNullOrWhiteSpace(request.CurrentPath)
            && File.Exists(request.CurrentPath)
            && IsSupportedImageFile(request.CurrentPath)
            && IsPathInScope(request.CurrentPath, folder, request.IncludeSubfolders);

        if (!forceAdvance && currentValid && request.LastChangedUtc is DateTime lastUtc && utcNow - lastUtc < interval)
        {
            return new SlideshowResolution(request.CurrentPath, StateChanged: false);
        }

        lock (_sync)
        {
            if (!string.Equals(_cachedFolder, folder, StringComparison.OrdinalIgnoreCase)
                || _cachedSubfolders != request.IncludeSubfolders
                || _cachedShuffle != request.Shuffle
                || _queueIndex >= _queue.Count)
            {
                RebuildQueueLocked(folder, request.IncludeSubfolders, request.Shuffle, request.CurrentPath, ct);
            }

            string? next = TakeNextExistingLocked();
            if (next == null)
            {
                RebuildQueueLocked(folder, request.IncludeSubfolders, request.Shuffle, request.CurrentPath, ct);
                next = TakeNextExistingLocked();
            }

            bool stateChanged = next != null || !string.IsNullOrEmpty(request.CurrentPath) || request.LastChangedUtc.HasValue;
            return new SlideshowResolution(next, stateChanged);
        }
    }

    private void RebuildQueueLocked(string folder, bool includeSubfolders, bool shuffle, string? avoidFirst, CancellationToken ct)
    {
        _cachedFolder = folder;
        _cachedSubfolders = includeSubfolders;
        _cachedShuffle = shuffle;
        _queueIndex = 0;

        var files = ScanImageFiles(folder, includeSubfolders, ct);
        if (files.Count > 1)
        {
            if (shuffle)
            {
                _random.Shuffle(CollectionsMarshal.AsSpan(files));
                if (!string.IsNullOrEmpty(avoidFirst) && string.Equals(files[0], avoidFirst, StringComparison.OrdinalIgnoreCase))
                {
                    (files[0], files[1]) = (files[1], files[0]);
                }
            }
            else if (!string.IsNullOrEmpty(avoidFirst))
            {
                int idx = files.FindIndex(p => string.Equals(p, avoidFirst, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    int start = (idx + 1) % files.Count;
                    files = [.. files[start..], .. files[..start]];
                }
            }
        }

        _queue = files;
    }

    private string? TakeNextExistingLocked()
    {
        while (_queueIndex < _queue.Count)
        {
            string candidate = _queue[_queueIndex++];
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static List<string> ScanImageFiles(string? folderPath, bool includeSubfolders, CancellationToken ct = default)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return results;

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = includeSubfolders,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            foreach (string file in Directory.EnumerateFiles(folderPath, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                if (IsSupportedImageFile(file)) results.Add(file);
            }

            results.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Safe.Log(ex, "WallpaperSlideshowService.ScanImageFiles"); }

        return results;
    }

    internal static bool IsPathInScope(string filePath, string folderPath, bool includeSubfolders)
    {
        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string fullFolder = NormalizeDir(folderPath);
            if (!includeSubfolders)
            {
                string? dir = Path.GetDirectoryName(fullFile);
                return dir != null && string.Equals(NormalizeDir(dir), fullFolder, StringComparison.OrdinalIgnoreCase);
            }

            return fullFile.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
