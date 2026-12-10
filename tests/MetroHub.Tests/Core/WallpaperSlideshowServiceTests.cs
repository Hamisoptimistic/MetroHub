using System;
using System.Collections.Generic;
using System.IO;
using MetroHub.Core.Services;
using Xunit;

namespace MetroHub.Tests;

public class WallpaperSlideshowServiceTests : IDisposable
{
    private readonly string _tempDir;

    public WallpaperSlideshowServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MetroHub_SlideshowTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup lock in test teardown
        }
    }

    [Fact]
    public void ScanImageFiles_IncludesImagesOnly_AndRespectsIncludeSubfolders()
    {
        string imgA = CreateFile("a.jpg");
        string imgB = CreateFile("b.webp");
        CreateFile("video.mp4");
        CreateFile("notes.txt");
        string subImg = CreateFile(Path.Combine("Nature", "c.png"));

        var topOnly = WallpaperSlideshowService.ScanImageFiles(_tempDir, includeSubfolders: false);
        Assert.Equal([imgA, imgB], topOnly);

        var withSubs = WallpaperSlideshowService.ScanImageFiles(_tempDir, includeSubfolders: true);
        Assert.Equal([imgA, imgB, subImg], withSubs);
    }

    [Fact]
    public void ResolveSlide_SequentialMode_FollowsAlphabeticalOrderAndPersistsUntilIntervalElapses()
    {
        string imgA = CreateFile("01_alpha.png");
        string imgB = CreateFile("02_beta.jpg");
        string imgC = CreateFile("03_gamma.bmp");

        var service = new WallpaperSlideshowService(new Random(42));
        var t0 = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

        var first = service.ResolveSlide(
            new SlideshowRequest(_tempDir, false, 30, Shuffle: false, CurrentPath: null, LastChangedUtc: null),
            t0);
        Assert.Equal(imgA, first.FilePath);
        Assert.True(first.StateChanged);

        // Before 30 minutes pass, keep the active wallpaper
        var beforeInterval = service.ResolveSlide(
            new SlideshowRequest(_tempDir, false, 30, Shuffle: false, CurrentPath: imgA, LastChangedUtc: t0),
            t0.AddMinutes(15));
        Assert.Equal(imgA, beforeInterval.FilePath);
        Assert.False(beforeInterval.StateChanged);

        // After 30 minutes pass, advance in alphabetical order
        var second = service.ResolveSlide(
            new SlideshowRequest(_tempDir, false, 30, Shuffle: false, CurrentPath: imgA, LastChangedUtc: t0),
            t0.AddMinutes(30));
        Assert.Equal(imgB, second.FilePath);
        Assert.True(second.StateChanged);

        var third = service.ResolveSlide(
            new SlideshowRequest(_tempDir, false, 30, Shuffle: false, CurrentPath: imgB, LastChangedUtc: t0.AddMinutes(30)),
            t0.AddMinutes(60));
        Assert.Equal(imgC, third.FilePath);
        Assert.True(third.StateChanged);
    }

    [Fact]
    public void ResolveSlide_ShuffleMode_PlaysAllImagesBeforeRepeating()
    {
        string[] files =
        [
            CreateFile("01.jpg"),
            CreateFile("02.jpg"),
            CreateFile("03.jpg"),
            CreateFile("04.jpg")
        ];

        var service = new WallpaperSlideshowService(new Random(1234));
        var t = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var seenFirstCycle = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? current = null;
        for (int i = 0; i < files.Length; i++)
        {
            var res = service.ResolveSlide(
                new SlideshowRequest(_tempDir, false, 10, Shuffle: true, CurrentPath: current, LastChangedUtc: t),
                t.AddMinutes(10 * (i + 1)),
                forceAdvance: true);

            Assert.NotNull(res.FilePath);
            Assert.True(seenFirstCycle.Add(res.FilePath!));
            current = res.FilePath;
        }

        Assert.Equal(4, seenFirstCycle.Count);

        // Next cycle must not immediately repeat the last shown image
        var nextCycleFirst = service.ResolveSlide(
            new SlideshowRequest(_tempDir, false, 10, Shuffle: true, CurrentPath: current, LastChangedUtc: t),
            t.AddMinutes(50),
            forceAdvance: true);

        Assert.NotNull(nextCycleFirst.FilePath);
        Assert.NotEqual(current, nextCycleFirst.FilePath);
    }

    [Fact]
    public void ResolveSlide_SubfolderDisabledWhileSubfolderImageActive_PicksRootImageImmediately()
    {
        string rootImg = CreateFile("root.jpg");
        string subImg = CreateFile(Path.Combine("Sub", "nested.jpg"));

        var service = new WallpaperSlideshowService(new Random(1));
        var t = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

        // Only 5 minutes elapsed (interval 60), but current file is in a subfolder while IncludeSubfolders is false
        var res = service.ResolveSlide(
            new SlideshowRequest(_tempDir, IncludeSubfolders: false, 60, Shuffle: false, CurrentPath: subImg, LastChangedUtc: t),
            t.AddMinutes(5));

        Assert.Equal(rootImg, res.FilePath);
        Assert.True(res.StateChanged);
    }

    private string CreateFile(string relativePath)
    {
        string fullPath = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, [1, 2, 3]);
        return fullPath;
    }
}
