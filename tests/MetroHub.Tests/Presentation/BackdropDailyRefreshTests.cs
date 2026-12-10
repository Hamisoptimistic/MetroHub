using System;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controllers;
using Xunit;

namespace MetroHub.Tests;

public class BackdropDailyRefreshTests
{
    [Fact]
    public void GetEffectiveDailyDate_RollsOverAt1202AmLocal()
    {
        var beforeRollover = new DateTime(2026, 12, 10, 0, 1, 59, DateTimeKind.Local);
        var atRollover = new DateTime(2026, 12, 10, 0, 2, 0, DateTimeKind.Local);

        Assert.Equal(new DateTime(2026, 12, 9), DailyWallpaperService.GetEffectiveDailyDate(beforeRollover));
        Assert.Equal(new DateTime(2026, 12, 10), DailyWallpaperService.GetEffectiveDailyDate(atRollover));
    }

    [Fact]
    public void ShouldRefreshDailyBackdrop_SameEffectiveDayUpToDate_ReturnsFalse()
    {
        var day = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Local);
        var now = day.AddHours(10);

        bool refresh = BackdropManager.ShouldRefreshDailyBackdrop(
            "BingDaily",
            isBackdropConfigured: true,
            loadedEffectiveDate: day,
            upToDate: true,
            lastAttemptLocal: day.AddHours(8),
            nowLocal: now);

        Assert.False(refresh);
    }

    [Fact]
    public void ShouldRefreshDailyBackdrop_WaitsUntil1202AmLocalToRollOver()
    {
        var dec9 = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Local);
        var at1201Am = new DateTime(2026, 12, 10, 0, 1, 0, DateTimeKind.Local);
        var at1202Am = new DateTime(2026, 12, 10, 0, 2, 0, DateTimeKind.Local);

        bool beforeGrace = BackdropManager.ShouldRefreshDailyBackdrop(
            "SpotlightDaily",
            isBackdropConfigured: true,
            loadedEffectiveDate: dec9,
            upToDate: true,
            lastAttemptLocal: dec9.AddHours(20),
            nowLocal: at1201Am);

        bool afterGrace = BackdropManager.ShouldRefreshDailyBackdrop(
            "SpotlightDaily",
            isBackdropConfigured: true,
            loadedEffectiveDate: dec9,
            upToDate: true,
            lastAttemptLocal: dec9.AddHours(20),
            nowLocal: at1202Am);

        Assert.False(beforeGrace);
        Assert.True(afterGrace);
    }

    [Fact]
    public void ShouldRefreshDailyBackdrop_OfflineFallback_RespectsCooldownThenRetries()
    {
        var day = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Local);
        var attempt = day.AddHours(8);

        bool tooSoon = BackdropManager.ShouldRefreshDailyBackdrop(
            "BingDaily",
            isBackdropConfigured: true,
            loadedEffectiveDate: day,
            upToDate: false,
            lastAttemptLocal: attempt,
            nowLocal: attempt.AddMinutes(5));

        bool afterCooldown = BackdropManager.ShouldRefreshDailyBackdrop(
            "BingDaily",
            isBackdropConfigured: true,
            loadedEffectiveDate: day,
            upToDate: false,
            lastAttemptLocal: attempt,
            nowLocal: attempt.AddMinutes(15));

        Assert.False(tooSoon);
        Assert.True(afterCooldown);
    }

    [Fact]
    public void ShouldRefreshDailyBackdrop_NonDailyBackdropWhenConfigured_ReturnsFalse()
    {
        var yesterday = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Local);
        var today = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Local);

        bool refresh = BackdropManager.ShouldRefreshDailyBackdrop(
            "Mica",
            isBackdropConfigured: true,
            loadedEffectiveDate: yesterday,
            upToDate: false,
            lastAttemptLocal: yesterday,
            nowLocal: today);

        Assert.False(refresh);
    }

    [Theory]
    [InlineData("https://www.bing.com/th?id=OHR.New_UHD.jpg", "https://www.bing.com/th?id=OHR.Old_UHD.jpg", true)]
    [InlineData("https://www.bing.com/th?id=OHR.Old_UHD.jpg", "https://www.bing.com/th?id=OHR.Old_UHD.jpg", false)]
    [InlineData("https://www.bing.com/th?id=OHR.First_UHD.jpg", null, true)]
    [InlineData(null, "https://www.bing.com/th?id=OHR.Old_UHD.jpg", false)]
    public void IsNewDailyImageUrl_DetectsFreshVsLaggedFeed(string? fetchedUrl, string? savedUrl, bool expected)
    {
        bool actual = DailyWallpaperService.IsNewDailyImageUrl(fetchedUrl, savedUrl);
        Assert.Equal(expected, actual);
    }
}
