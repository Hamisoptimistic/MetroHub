using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using MetroHub.Presentation.Controllers;
using MetroHub.Presentation.Shaders;
using Xunit;

namespace MetroHub.Tests;

public sealed class BackdropShaderEffectTests
{
    [Fact]
    public void BytecodeLoads_FromEmbeddedStream_Successfully()
    {
        WpfTestHost.RunSta(() =>
        {
            var effect = MetroShaderEffect.TryCreate("Starfield");
            Assert.NotNull(effect);

            Assert.NotNull(effect.PixelShader);
            Assert.True(effect.PixelShader.IsFrozen);
            Assert.Equal(MetroShaderEffect.DefaultStarfieldParams, effect.EffectParams);
            Assert.Equal(0.97, effect.EffectParams.X);
            Assert.Equal(1080.0, effect.EffectParams.Y);
            Assert.Equal(1.0, effect.EffectParams.Z);
            Assert.Equal(1.4, effect.EffectParams.W);
        });
    }

    [Fact]
    public void GetOrCreatePixelShader_CachesAndReusesInstance()
    {
        WpfTestHost.RunSta(() =>
        {
            var ps1 = MetroShaderEffect.GetOrCreatePixelShader("Starfield");
            var ps2 = MetroShaderEffect.GetOrCreatePixelShader("Starfield");

            Assert.NotNull(ps1);
            Assert.Same(ps1, ps2);
            Assert.True(ps1.IsFrozen);
        });
    }

    [Fact]
    public void MetroShaderEffect_CustomParameters_AreRetained()
    {
        WpfTestHost.RunSta(() =>
        {
            var custom = new Point4D(24.0, 0.012, 3.0, 1.8);
            var effect = new MetroShaderEffect("Starfield", custom);

            Assert.Equal(custom, effect.EffectParams);
            Assert.Equal("Starfield", effect.ShaderName);
        });
    }

    [Fact]
    public void GetOrCreatePixelShader_ThrowsOnInvalidShaderName()
    {
        WpfTestHost.RunSta(() =>
        {
            Assert.Throws<InvalidOperationException>(() =>
                MetroShaderEffect.GetOrCreatePixelShader("NonExistentShader_ABC123"));
        });
    }

    [Fact]
    public void BackdropShaderDriver_AttachAndDetach_ManagesActiveState()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;

            Assert.False(driver.IsRendering);
            Assert.Null(driver.ActiveEffect);

            driver.Attach(effect);
            Assert.Same(effect, driver.ActiveEffect);

            // Window is not visible initially, so driver must not run rendering loop
            Assert.False(driver.IsRendering);

            driver.Detach();
            Assert.Null(driver.ActiveEffect);
            Assert.False(driver.IsRendering);
        });
    }

    [Fact]
    public void BackdropShaderDriver_ThrowsOnNullEffectOrWindow()
    {
        WpfTestHost.RunSta(() =>
        {
            Assert.Throws<ArgumentNullException>(() => new BackdropShaderDriver(null!));

            var window = new Window();
            using var driver = new BackdropShaderDriver(window);
            Assert.Throws<ArgumentNullException>(() => driver.Attach(null!));
        });
    }

    [Fact]
    public void BackdropShaderDriver_Tick_UpdatesFrameState()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            driver.Attach(effect);

            // Initial FrameState
            Assert.Equal(0, effect.FrameState.X);

            driver.Tick();

            // FrameState.Y is aspect ratio (defaults to fallback 16/9 if window has no layout yet)
            Assert.True(effect.FrameState.Y > 0);
            Assert.True(Math.Abs(effect.FrameState.Y - (16.0 / 9.0)) < 0.001 || effect.FrameState.Y > 0.5);
        });
    }

    [Fact]
    public void BackdropShaderDriver_Tick_CalculatesTargetAspectRatio()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            var target = new Border { Width = 2560, Height = 1080 };
            target.Measure(new Size(2560, 1080));
            target.Arrange(new Rect(0, 0, 2560, 1080));

            using var driver = new BackdropShaderDriver(window, target) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            driver.Attach(effect);

            driver.Tick();

            double expectedAspect = 2560.0 / 1080.0;
            Assert.Equal(expectedAspect, effect.FrameState.Y, 4);
        });
    }

    [Fact]
    public void BackdropShaderDriver_Tick_GracefullyHandlesInvalidDimensions()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window { Width = 0, Height = 0 };
            var target = new Border { Width = 0, Height = 0 };

            using var driver = new BackdropShaderDriver(window, target) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            driver.Attach(effect);

            driver.Tick();

            // Must fall back to 16/9 and not produce NaN or 0
            Assert.False(double.IsNaN(effect.FrameState.Y));
            Assert.False(double.IsInfinity(effect.FrameState.Y));
            Assert.True(effect.FrameState.Y > 0);
        });
    }

    [Fact]
    public void BackdropShaderDriver_SkipsMouseStateUpdates_ForNonMouseShaders()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            using var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };

            var starfield = MetroShaderEffect.TryCreate("Starfield")!;
            var sentinel = new Point4D(0.12, 0.34, 0.0, 0.56);
            starfield.MouseState = sentinel;
            Assert.Equal(ShaderFeatures.None, starfield.Features);

            driver.Attach(starfield);
            driver.Tick();
            Assert.Equal(sentinel, starfield.MouseState);

            var rainyGlass = MetroShaderEffect.TryCreateOverlayEffect("RainyGlass")!;
            rainyGlass.MouseState = sentinel;
            Assert.Equal(ShaderFeatures.None, rainyGlass.Features);

            driver.Attach(rainyGlass);
            driver.Tick();
            Assert.Equal(sentinel, rainyGlass.MouseState);

            var autumnLeaves = MetroShaderEffect.TryCreate("AutumnLeaves")!;
            Assert.NotNull(autumnLeaves.PixelShader);
            Assert.True(autumnLeaves.PixelShader.IsFrozen);
            Assert.Equal(new Point4D(1.0, 1.0, 0.0, 0.0), autumnLeaves.EffectParams);
            autumnLeaves.MouseState = sentinel;
            Assert.Equal(ShaderFeatures.None, autumnLeaves.Features);

            driver.Attach(autumnLeaves);
            driver.Tick();
            Assert.Equal(sentinel, autumnLeaves.MouseState);

            var meadow = MetroShaderEffect.TryCreate("Meadow")!;
            meadow.MouseState = sentinel;
            Assert.Equal(ShaderFeatures.MouseState, meadow.Features);

            driver.Attach(meadow);
            driver.Tick();
            Assert.NotEqual(sentinel, meadow.MouseState);

            var planet = MetroShaderEffect.TryCreate("Earth_Cinematic")!;
            Assert.Equal(ShaderFeatures.MouseState | ShaderFeatures.DragYaw, planet.Features);

            var caustics = MetroShaderEffect.TryCreate("WaterCaustics")!;
            Assert.Equal(ShaderFeatures.PaletteCycle, caustics.Features);

            var ink = MetroShaderEffect.TryCreate("Ink")!;
            Assert.Equal(ShaderFeatures.DropArray, ink.Features);
        });
    }

    [Fact]
    public void BackdropShaderDriver_WindowClose_AutomaticallyDisposes()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false
            };
            var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            driver.Attach(effect);

            window.Close();

            // Driver must be detached and disposed on window close
            Assert.Null(driver.ActiveEffect);
            Assert.False(driver.IsRendering);

            // Further Attach calls on disposed driver should be safe no-ops
            driver.Attach(effect);
            Assert.Null(driver.ActiveEffect);
        });
    }

    [Fact]
    public void BackdropShaderDriver_StateAndVisibilityTransitions_ControlRendering()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false
            };
            using var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            driver.Attach(effect);

            // Initially not visible
            Assert.False(driver.IsRendering);

            // Window shown -> rendering starts
            window.Show();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.True(driver.IsRendering);

            // Window minimized -> rendering halts
            window.WindowState = WindowState.Minimized;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.False(driver.IsRendering);

            // Window restored -> rendering resumes
            window.WindowState = WindowState.Normal;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.True(driver.IsRendering);

            // Window hidden -> rendering halts
            window.Hide();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.False(driver.IsRendering);

            window.Close();
        });
    }

    [Fact]
    public void BackdropShaderDriver_WithoutHardwareAcceleration_DoesNotRender()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false
            };
            // BypassHardwareTierCheck is false by default
            using var driver = new BackdropShaderDriver(window);
            var effect = MetroShaderEffect.TryCreate("Starfield")!;

            driver.Attach(effect);
            window.Show();

            if (!BackdropShaderDriver.IsHardwareAccelerated)
            {
                Assert.False(driver.IsRendering);
            }

            window.Close();
        });
    }

    [Fact]
    public void MetroShaderEffect_InputProperty_InitializedProperly()
    {
        WpfTestHost.RunSta(() =>
        {
            var effect = MetroShaderEffect.TryCreate("Starfield")!;
            Assert.NotNull(MetroShaderEffect.InputProperty);
            Assert.NotNull(effect.Input);
            Assert.Equal("ImplicitInputBrush", effect.Input.GetType().Name);
        });
    }

    [Fact]
    public void MetroShaderEffect_PatternMatchingFactory_ResolvesEffects()
    {
        WpfTestHost.RunSta(() =>
        {
            Assert.True(MetroShaderEffect.IsSupported("Starfield"));
            Assert.True(MetroShaderEffect.IsSupported("starfield"));
            Assert.False(MetroShaderEffect.IsSupported("NonExistentEffect"));
            Assert.False(MetroShaderEffect.IsSupported(null));

            var effect = MetroShaderEffect.TryCreate("Starfield");
            Assert.NotNull(effect);
            Assert.Equal("Starfield", effect.ShaderName);
            Assert.Equal(MetroShaderEffect.DefaultStarfieldParams, effect.EffectParams);

            var nonExistent = MetroShaderEffect.TryCreate("NonExistentEffect");
            Assert.Null(nonExistent);
        });
    }

    [Fact]
    public void MetroShaderEffect_PebblesVariants_ResolveProperly()
    {
        WpfTestHost.RunSta(() =>
        {
            Assert.True(MetroShaderEffect.IsSupported("Pebbles"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Rose"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Amber"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Ice"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Obsidian"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Rerank"));
            Assert.True(MetroShaderEffect.IsSupported("Pebbles_Translate"));

            var rose = MetroShaderEffect.TryCreate("Pebbles_Rose");
            Assert.NotNull(rose);
            Assert.Equal("Pebbles", rose.ShaderName);
            Assert.Equal(0.0, rose.EffectParams.W);

            var amber = MetroShaderEffect.TryCreate("Pebbles_Amber");
            Assert.NotNull(amber);
            Assert.Equal("Pebbles", amber.ShaderName);
            Assert.Equal(1.0, amber.EffectParams.W);

            var ice = MetroShaderEffect.TryCreate("Pebbles_Ice");
            Assert.NotNull(ice);
            Assert.Equal("Pebbles", ice.ShaderName);
            Assert.Equal(2.0, ice.EffectParams.W);
        });
    }

    [Fact]
    public void MetroShaderEffect_SpectrumVariants_ResolveProperly()
    {
        WpfTestHost.RunSta(() =>
        {
            Assert.True(MetroShaderEffect.IsSupported("Spectrum"));
            Assert.True(MetroShaderEffect.IsSupported("Spectrum_NorthSmall"));
            Assert.True(MetroShaderEffect.IsSupported("Spectrum_Prism"));
            Assert.True(MetroShaderEffect.IsSupported("Spectrum_Sunset"));

            var northSmall = MetroShaderEffect.TryCreate("Spectrum_NorthSmall");
            Assert.NotNull(northSmall);
            Assert.Equal("Spectrum", northSmall.ShaderName);
            Assert.Equal(0.0, northSmall.EffectParams.X);

            var prism = MetroShaderEffect.TryCreate("Spectrum_Prism");
            Assert.NotNull(prism);
            Assert.Equal("Spectrum", prism.ShaderName);
            Assert.Equal(1.0, prism.EffectParams.X);

            var sunset = MetroShaderEffect.TryCreate("Spectrum_Sunset");
            Assert.NotNull(sunset);
            Assert.Equal("Spectrum", sunset.ShaderName);
            Assert.Equal(2.0, sunset.EffectParams.X);
        });
    }

    [Fact]
    public void MetroShaderEffect_RainyGlassOverlay_UsesImplicitInput_AndTogglesOverWallpaper()
    {
        string tempPng = WriteTempTinyPng();
        try
        {
            WpfTestHost.RunSta(() =>
            {
                Assert.False(MetroShaderEffect.IsSupported("RainyGlass"));
                Assert.True(MetroShaderEffect.IsOverlayEffectSupported("RainyGlass"));
                Assert.True(MetroShaderEffect.IsOverlayEffectSupported("rainyglass"));

                var standaloneOverlay = MetroShaderEffect.TryCreateOverlayEffect("RainyGlass");
                Assert.NotNull(standaloneOverlay);
                Assert.Equal("RainyGlass", standaloneOverlay.ShaderName);
                Assert.Equal(MetroShaderEffect.DefaultRainyGlassParams, standaloneOverlay.EffectParams);
                Assert.NotNull(standaloneOverlay.PixelShader);
                Assert.True(standaloneOverlay.PixelShader.IsFrozen);
                Assert.NotNull(standaloneOverlay.Input);
                Assert.Equal("ImplicitInputBrush", standaloneOverlay.Input.GetType().Name);

                var window = new Window();
                _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                try
                {
                    var settings = new MetroHub.Core.Models.AppSettings
                    {
                        BackdropType = "Wallpaper",
                        CustomWallpaperPath = tempPng,
                        WallpaperParallax = false,
                        WallpaperOverlayEffect = "RainyGlass"
                    };

                    var hostGrid = new Grid();
                    var shaderHost = new System.Windows.Shapes.Rectangle();
                    var image = new Image();
                    var scrim = new Border();

                    hostGrid.Children.Add(shaderHost);
                    hostGrid.Children.Add(image);
                    hostGrid.Children.Add(scrim);

                    using var manager = new BackdropManager(
                        window,
                        () => settings,
                        null,
                        hostGrid,
                        image,
                        null,
                        scrim,
                        null,
                        null,
                        null,
                        (_, _) => { },
                        null,
                        shaderHost);
                    manager.ShaderDriver.BypassHardwareTierCheck = true;

                    RunStaTask(() => manager.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None));

                    var applied = Assert.IsType<MetroShaderEffect>(image.Effect);
                    Assert.Equal("RainyGlass", applied.ShaderName);
                    Assert.Equal(1.0, applied.EffectParams.W);
                    var blurredBrush = Assert.IsType<System.Windows.Media.ImageBrush>(applied.NightInput);
                    Assert.True(blurredBrush.IsFrozen);
                    Assert.Equal(System.Windows.Media.Stretch.UniformToFill, blurredBrush.Stretch);
                    Assert.Null(hostGrid.CacheMode);
                    Assert.False(BackdropManager.WallpaperLayerCached);

                    settings.WallpaperOverlayEffect = "None";
                    RunStaTask(() => manager.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None));

                    Assert.Null(image.Effect);
                    Assert.IsType<System.Windows.Media.BitmapCache>(hostGrid.CacheMode);
                    Assert.True(BackdropManager.WallpaperLayerCached);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            if (System.IO.File.Exists(tempPng))
            {
                System.IO.File.Delete(tempPng);
            }
        }
    }

    [Theory]
    [InlineData("Wallpaper", true, false, true)]
    [InlineData("DesktopWallpaper", true, false, true)]
    [InlineData("BingDaily", true, false, true)]
    [InlineData("SpotlightDaily", true, false, true)]
    [InlineData("LiveShader", false, true, true)]
    [InlineData("Mica", false, false, false)]
    [InlineData("Acrylic", false, false, false)]
    [InlineData("None", false, false, false)]
    public void BackdropManager_BackdropClassification_ReturnsExpected(
        string backdropType,
        bool expectedStatic,
        bool expectedLive,
        bool expectedWallpaper)
    {
        Assert.Equal(expectedStatic, BackdropManager.IsStaticWallpaper(backdropType));
        Assert.Equal(expectedLive, BackdropManager.IsLiveShader(backdropType));
        Assert.Equal(expectedWallpaper, BackdropManager.IsWallpaperBackdrop(backdropType));
    }

    [Fact]
    public void BackdropManager_LiveShader_AppliesToShaderHost_WithoutImageSource()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            var settings = new MetroHub.Core.Models.AppSettings
            {
                BackdropType = "LiveShader",
                WallpaperEffect = "Starfield"
            };

            var hostGrid = new Grid();
            var shaderHost = new System.Windows.Shapes.Rectangle();
            var image = new Image();
            var scrim = new Border();

            hostGrid.Children.Add(shaderHost);
            hostGrid.Children.Add(image);
            hostGrid.Children.Add(scrim);

            using var manager = new BackdropManager(
                window,
                () => settings,
                null,
                hostGrid,
                image,
                null,
                scrim,
                null,
                null,
                null,
                (_, _) => { },
                null,
                shaderHost);

            manager.ShaderDriver.BypassHardwareTierCheck = true;

            var task = manager.UpdateLiveShaderDisplayAsync(System.Threading.CancellationToken.None);
            Assert.True(task.IsCompleted);

            Assert.Equal(Visibility.Visible, hostGrid.Visibility);
            Assert.Equal(Visibility.Visible, shaderHost.Visibility);
            Assert.NotNull(shaderHost.Effect);
            Assert.IsType<MetroShaderEffect>(shaderHost.Effect);

            // Zero RAM: WallpaperImage must NOT have any source and must be collapsed
            Assert.Null(image.Source);
            Assert.Equal(Visibility.Collapsed, image.Visibility);
        });
    }

    [Fact]
    public void BackdropManager_StaticWallpaper_CachesHostAndClearsOnBackdropSwitch()
    {
        string tempPng = WriteTempTinyPng();
        try
        {
            WpfTestHost.RunSta(() =>
            {
                var window = new Window();
                _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                try
                {
                    var settings = new MetroHub.Core.Models.AppSettings
                    {
                        BackdropType = "Wallpaper",
                        CustomWallpaperPath = tempPng,
                        WallpaperParallax = false,
                        WallpaperDimOpacity = 0.70
                    };

                    var hostGrid = new Grid();
                    var shaderHost = new System.Windows.Shapes.Rectangle();
                    var image = new Image();
                    var scrim = new Border();

                    hostGrid.Children.Add(shaderHost);
                    hostGrid.Children.Add(image);
                    hostGrid.Children.Add(scrim);

                    using var manager = new BackdropManager(
                        window,
                        () => settings,
                        null,
                        hostGrid,
                        image,
                        null,
                        scrim,
                        null,
                        null,
                        null,
                        (_, _) => { },
                        null,
                        shaderHost);

                    RunStaTask(() => manager.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None));

                    var hostCache = Assert.IsType<System.Windows.Media.BitmapCache>(hostGrid.CacheMode);
                    Assert.Equal(1.0, hostCache.RenderAtScale);
                    Assert.False(hostCache.SnapsToDevicePixels);
                    Assert.False(hostCache.EnableClearType);
                    Assert.Null(image.CacheMode);
                    Assert.Equal(1.0, image.Opacity);
                    Assert.True(BackdropManager.WallpaperLayerCached);

                    // Switching to LiveShader clears host cache and resets host state
                    settings.BackdropType = "LiveShader";
                    settings.WallpaperEffect = "Starfield";
                    manager.ShaderDriver.BypassHardwareTierCheck = true;
                    RunStaTask(() => manager.UpdateLiveShaderDisplayAsync(System.Threading.CancellationToken.None));

                    Assert.Null(hostGrid.CacheMode);
                    Assert.Null(image.CacheMode);
                    Assert.False(BackdropManager.WallpaperLayerCached);
                    Assert.Equal(1.0, hostGrid.Opacity);
                    Assert.Equal(new Thickness(0), hostGrid.Margin);

                    // Reload static wallpaper, then switch to Mica
                    settings.BackdropType = "Wallpaper";
                    RunStaTask(() => manager.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None));
                    Assert.IsType<System.Windows.Media.BitmapCache>(hostGrid.CacheMode);
                    Assert.True(BackdropManager.WallpaperLayerCached);

                    settings.BackdropType = "Mica";
                    manager.ApplyConfiguredBackdrop();

                    Assert.Null(hostGrid.CacheMode);
                    Assert.Null(image.CacheMode);
                    Assert.False(BackdropManager.WallpaperLayerCached);
                    Assert.Equal(1.0, hostGrid.Opacity);
                    Assert.Equal(new Thickness(0), hostGrid.Margin);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            if (System.IO.File.Exists(tempPng))
            {
                System.IO.File.Delete(tempPng);
            }
        }
    }

    [Fact]
    public void BackdropManager_LiveShader_CachesContentScrollViewer_AndClearsOnMicaSwitch()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            try
            {
                var settings = new MetroHub.Core.Models.AppSettings
                {
                    BackdropType = "LiveShader",
                    WallpaperEffect = "FluidWaves"
                };

                var hostGrid = new Grid();
                var shaderHost = new System.Windows.Shapes.Rectangle();
                var image = new Image();
                var scrim = new Border();
                var scrollViewer = new ScrollViewer();

                hostGrid.Children.Add(shaderHost);
                hostGrid.Children.Add(image);
                hostGrid.Children.Add(scrim);

                using var manager = new BackdropManager(
                    window,
                    () => settings,
                    null,
                    hostGrid,
                    image,
                    null,
                    scrim,
                    null,
                    null,
                    scrollViewer,
                    (_, _) => { },
                    null,
                    shaderHost);

                manager.ShaderDriver.BypassHardwareTierCheck = true;

                RunStaTask(() => manager.UpdateLiveShaderDisplayAsync(System.Threading.CancellationToken.None));
                var cache = Assert.IsType<System.Windows.Media.BitmapCache>(scrollViewer.CacheMode);
                Assert.Equal(1.0, cache.RenderAtScale);
                Assert.False(cache.EnableClearType);
                Assert.True(cache.SnapsToDevicePixels);

                settings.BackdropType = "Mica";
                manager.ApplyConfiguredBackdrop();
                Assert.Null(scrollViewer.CacheMode);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void BackdropManager_LiveShader_FoldsDimIntoShader_AndCollapsesScrim()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window();
            _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            try
            {
                var settings = new MetroHub.Core.Models.AppSettings
                {
                    BackdropType = "LiveShader",
                    WallpaperEffect = "FluidWaves",
                    WallpaperDimOpacity = 0.70
                };

                var hostGrid = new Grid();
                var shaderHost = new System.Windows.Shapes.Rectangle();
                var image = new Image();
                var scrim = new Border();

                hostGrid.Children.Add(shaderHost);
                hostGrid.Children.Add(image);
                hostGrid.Children.Add(scrim);

                using var manager = new BackdropManager(
                    window,
                    () => settings,
                    null,
                    hostGrid,
                    image,
                    null,
                    scrim,
                    null,
                    null,
                    null,
                    (_, _) => { },
                    null,
                    shaderHost);

                manager.ShaderDriver.BypassHardwareTierCheck = true;

                RunStaTask(() => manager.UpdateLiveShaderDisplayAsync(System.Threading.CancellationToken.None));
                var effect = Assert.IsType<MetroShaderEffect>(shaderHost.Effect);
                Assert.Equal(0.30, effect.DimScale, 3);
                Assert.Equal(Visibility.Collapsed, scrim.Visibility);

                manager.SetWallpaperDim(0.85);
                Assert.Equal(0.15, effect.DimScale, 3);
                Assert.Equal(Visibility.Collapsed, scrim.Visibility);

                settings.BackdropType = "Mica";
                manager.ApplyConfiguredBackdrop();
                Assert.Equal(Visibility.Visible, scrim.Visibility);
                var brush = Assert.IsType<System.Windows.Media.SolidColorBrush>(scrim.Background);
                Assert.Equal((byte)(255 * 0.85), brush.Color.A);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void BackdropManager_VideoWallpaper_CachesContentScrollViewer_AndClearsOnTeardown()
    {
        string tempMp4 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"metrohub_vid_test_{Guid.NewGuid():N}.mp4");
        System.IO.File.WriteAllBytes(tempMp4, Array.Empty<byte>());
        try
        {
            WpfTestHost.RunSta(() =>
            {
                var window = new Window();
                _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                try
                {
                    var settings = new MetroHub.Core.Models.AppSettings
                    {
                        BackdropType = "Wallpaper",
                        CustomWallpaperPath = tempMp4,
                        WallpaperOverlayEffect = "None"
                    };

                    var hostGrid = new Grid();
                    var shaderHost = new System.Windows.Shapes.Rectangle();
                    var image = new Image();
                    var video = new MediaElement
                    {
                        LoadedBehavior = MediaState.Manual,
                        UnloadedBehavior = MediaState.Manual
                    };
                    var scrim = new Border();
                    var scrollViewer = new ScrollViewer();

                    hostGrid.Children.Add(shaderHost);
                    hostGrid.Children.Add(image);
                    hostGrid.Children.Add(video);
                    hostGrid.Children.Add(scrim);

                    using var manager = new BackdropManager(
                        window,
                        () => settings,
                        null,
                        hostGrid,
                        image,
                        video,
                        scrim,
                        null,
                        null,
                        scrollViewer,
                        (_, _) => { },
                        null,
                        shaderHost);

                    RunStaTask(() => manager.UpdateWallpaperDisplayAsync(System.Threading.CancellationToken.None));
                    var cache = Assert.IsType<System.Windows.Media.BitmapCache>(scrollViewer.CacheMode);
                    Assert.Equal(1.0, cache.RenderAtScale);
                    Assert.False(cache.EnableClearType);
                    Assert.True(cache.SnapsToDevicePixels);

                    manager.TeardownWallpaperVideo();
                    Assert.Null(scrollViewer.CacheMode);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            if (System.IO.File.Exists(tempMp4))
            {
                System.IO.File.Delete(tempMp4);
            }
        }
    }

    [Fact]
    public void BackdropManager_UpdateWallpaperParallax_TranslatesHostWithoutMovingChildImage()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new Window { Width = 300, Height = 300 };
            var sv = new ScrollViewer
            {
                Width = 300,
                Height = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            sv.Content = new Border { Width = 300, Height = 1000 };
            sv.ApplyTemplate();
            sv.Measure(new Size(300, 300));
            sv.Arrange(new Rect(0, 0, 300, 300));
            sv.UpdateLayout();
            sv.ScrollToVerticalOffset(350);
            sv.UpdateLayout();

            var settings = new MetroHub.Core.Models.AppSettings
            {
                BackdropType = "Wallpaper",
                WallpaperParallax = true
            };

            var hostGrid = new Grid();
            var childTranslate = new System.Windows.Media.TranslateTransform();

            using var manager = new BackdropManager(
                window,
                () => settings,
                null,
                hostGrid,
                null,
                null,
                null,
                childTranslate,
                null,
                sv,
                (_, _) => { });

            manager.UpdateWallpaperParallax();

            Assert.Equal(new Thickness(0, 0, 0, -90), hostGrid.Margin);
            var hostTranslate = Assert.IsType<System.Windows.Media.TranslateTransform>(hostGrid.RenderTransform);
            Assert.True(hostTranslate.Y < 0.0);
            Assert.Equal(-45.0, hostTranslate.Y);
            Assert.Equal(0.0, childTranslate.Y);

            settings.WallpaperParallax = false;
            manager.UpdateWallpaperParallax();

            Assert.Equal(new Thickness(0), hostGrid.Margin);
            Assert.Equal(0.0, hostTranslate.Y);
            Assert.Equal(0.0, childTranslate.Y);
        });
    }

    [Fact]
    public void VideoLoading_BytecodeLoads_AndDriverPopulatesDotRegisters()
    {
        WpfTestHost.RunSta(() =>
        {
            var effect = MetroShaderEffect.TryCreate("VideoLoading");
            Assert.NotNull(effect);
            Assert.NotNull(effect.PixelShader);
            Assert.True(effect.PixelShader.IsFrozen);

            var window = new Window();
            using var driver = new BackdropShaderDriver(window) { BypassHardwareTierCheck = true };
            driver.Attach(effect);
            driver.Tick();

            var firstDot = (Point4D)effect.GetValue(MetroShaderEffect.DropProperties[0]);
            Assert.InRange(firstDot.X, -1.0, 1.0);
            Assert.InRange(firstDot.Y, -1.0, 1.0);
            Assert.InRange(firstDot.Z, 0.0, 1.0);
            Assert.InRange(firstDot.W, 0.25, 1.0);

            var accentPack = (Point4D)effect.GetValue(MetroShaderEffect.DropProperties[16]);
            Assert.InRange(accentPack.X, 0.0, 1.0);
            Assert.InRange(accentPack.W, 0.0, 1.0);
        });
    }

    private static string WriteTempTinyPng()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"metrohub_wp_test_{Guid.NewGuid():N}.png");
        var pixels = new byte[] { 255, 0, 0, 255 };
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None);
        encoder.Save(fs);
        return path;
    }

    private static void RunStaTask(Func<System.Threading.Tasks.Task> asyncAction)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var previousContext = System.Threading.SynchronizationContext.Current;
        System.Threading.SynchronizationContext.SetSynchronizationContext(
            new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
        try
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var task = asyncAction();
            _ = task.ContinueWith(
                _ => dispatcher.BeginInvoke(() => frame.Continue = false),
                System.Threading.CancellationToken.None,
                System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                System.Threading.Tasks.TaskScheduler.Default);
            if (!task.IsCompleted)
            {
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
        }
        finally
        {
            System.Threading.SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }
}
