using MetroHub.Presentation.Controllers;
using Xunit;

namespace MetroHub.Tests;

public class BackdropCapabilityTests
{
    [Theory]
    [InlineData("Mica", false)]
    [InlineData("MicaAlt", false)]
    [InlineData("Acrylic", false)]
    [InlineData("DesktopWallpaper", true)]
    [InlineData("BingDaily", true)]
    [InlineData("SpotlightDaily", true)]
    [InlineData("Wallpaper", true)]
    [InlineData("Slideshow", true)]
    [InlineData("LiveShader", true)]
    public void SupportsDimming_MatchesBackdropCapabilities(string backdropType, bool expected)
    {
        Assert.Equal(expected, BackdropManager.SupportsDimming(backdropType));
    }

    [Theory]
    [InlineData("Mica", false)]
    [InlineData("MicaAlt", false)]
    [InlineData("Acrylic", false)]
    [InlineData("LiveShader", false)]
    [InlineData("DesktopWallpaper", true)]
    [InlineData("BingDaily", true)]
    [InlineData("SpotlightDaily", true)]
    [InlineData("Wallpaper", true)]
    [InlineData("Slideshow", true)]
    public void SupportsParallax_MatchesBackdropCapabilities(string backdropType, bool expected)
    {
        Assert.Equal(expected, BackdropManager.SupportsParallax(backdropType));
    }

    [Theory]
    [InlineData("Mica", false)]
    [InlineData("MicaAlt", false)]
    [InlineData("Acrylic", false)]
    [InlineData("LiveShader", false)]
    [InlineData("DesktopWallpaper", true)]
    [InlineData("BingDaily", true)]
    [InlineData("SpotlightDaily", true)]
    [InlineData("Wallpaper", true)]
    [InlineData("Slideshow", true)]
    public void SupportsOverlayEffects_MatchesBackdropCapabilities(string backdropType, bool expected)
    {
        Assert.Equal(expected, BackdropManager.SupportsOverlayEffects(backdropType));
    }
}
