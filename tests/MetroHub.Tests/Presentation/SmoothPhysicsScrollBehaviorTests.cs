using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Controls;
using MetroHub.Widgets.Catalog.Radio;
using MetroHub.Widgets.Catalog.Radio.Services;
using Xunit;

namespace MetroHub.Tests;

public sealed class SmoothPhysicsScrollBehaviorTests
{
    [Fact]
    public void EvaluateCriticallyDampedSpring_ConvergesMonotonicallyTowardTarget()
    {
        double x = 100.0;
        double v = 0.0;
        const double omega = 20.0;
        const double dt = 1.0 / 120.0; // 8.33ms (120Hz)

        // Iterate 75 frames (~625ms)
        for (int i = 0; i < 75; i++)
        {
            var (xNew, vNew) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(x, v, omega, dt);

            // In critical damping (zeta = 1.0) with zero initial velocity, x must never overshoot past 0
            Assert.True(xNew >= 0.0, $"Overshoot detected at step {i}: xNew = {xNew}");
            Assert.True(xNew <= x, $"Divergence detected at step {i}: xNew ({xNew}) > previous x ({x})");

            x = xNew;
            v = vNew;
        }

        // Must settle well within the rest threshold (0.05px)
        Assert.True(x < 0.05, $"Failed to settle: final x = {x}");
        Assert.True(Math.Abs(v) < 1.0, $"Failed to brake: final v = {v}");
    }

    [Fact]
    public void EvaluateCriticallyDampedSpring_IsFrameRateInvariant()
    {
        const double initialX = 150.0;
        const double initialV = 0.0;
        const double omega = 20.0;

        // Exactly 100ms across all 3 refresh rates:
        // 120Hz: 12 frames @ 1/120s = 0.100s
        double x120 = initialX, v120 = initialV;
        const double dt120 = 1.0 / 120.0;
        for (int i = 0; i < 12; i++)
        {
            (x120, v120) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(x120, v120, omega, dt120);
        }

        // 60Hz: 6 frames @ 1/60s = 0.100s
        double x60 = initialX, v60 = initialV;
        const double dt60 = 1.0 / 60.0;
        for (int i = 0; i < 6; i++)
        {
            (x60, v60) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(x60, v60, omega, dt60);
        }

        // 240Hz: 24 frames @ 1/240s = 0.100s
        double x240 = initialX, v240 = initialV;
        const double dt240 = 1.0 / 240.0;
        for (int i = 0; i < 24; i++)
        {
            (x240, v240) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(x240, v240, omega, dt240);
        }

        // Exact analytical solution: results across 60Hz, 120Hz, and 240Hz should match within 0.001px
        Assert.True(Math.Abs(x120 - x60) < 0.001, $"120Hz vs 60Hz mismatch: x120={x120}, x60={x60}");
        Assert.True(Math.Abs(x120 - x240) < 0.001, $"120Hz vs 240Hz mismatch: x120={x120}, x240={x240}");
    }

    [Fact]
    public void EvaluateCriticallyDampedSpring_ZeroOrNegativeDt_ReturnsInitialState()
    {
        var (xZero, vZero) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(42.0, 10.0, 20.0, 0.0);
        Assert.Equal(42.0, xZero);
        Assert.Equal(10.0, vZero);

        var (xNeg, vNeg) = SmoothPhysicsScrollBehavior.EvaluateCriticallyDampedSpring(42.0, 10.0, 20.0, -0.05);
        Assert.Equal(42.0, xNeg);
        Assert.Equal(10.0, vNeg);
    }

    [Theory]
    [InlineData(120, false)]   // 1 Notch down
    [InlineData(-120, false)]  // 1 Notch up
    [InlineData(240, false)]   // 2 Notches
    [InlineData(7, true)]      // Precision trackpad micro-delta
    [InlineData(-15, true)]    // Precision trackpad micro-delta
    [InlineData(33, true)]     // Precision trackpad sub-detent
    [InlineData(-58, true)]    // Precision trackpad sub-detent
    public void TouchpadDeltaDetection_ClassifiesSubDetentCorrectly(int delta, bool expectedIsSubDetent)
    {
        bool isSubDetent = (Math.Abs(delta) % 120) != 0;
        Assert.Equal(expectedIsSubDetent, isSubDetent);
    }

    [Fact]
    public void AttachToScrollViewer_EnablesAndDisablesCleanly_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var sv = new ScrollViewer();

            SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);
            Assert.True(SmoothPhysicsScrollBehavior.GetIsEnabled(sv));

            SmoothPhysicsScrollBehavior.CancelMomentum(sv);

            SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            Assert.False(SmoothPhysicsScrollBehavior.GetIsEnabled(sv));
        });
    }

    [Fact]
    public void IsOverNestedScrollContainer_DetectsScrollViewerAndTextBoxBase_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var parentSv = new ScrollViewer { Width = 300, Height = 300 };
            var childSv = new ScrollViewer
            {
                Width = 100,
                Height = 100,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var innerChild = new Border { Width = 100, Height = 400 };

            childSv.Content = innerChild;
            childSv.ApplyTemplate();
            childSv.Measure(new System.Windows.Size(100, 100));
            childSv.Arrange(new System.Windows.Rect(0, 0, 100, 100));
            childSv.UpdateLayout();

            parentSv.Content = childSv;
            parentSv.ApplyTemplate();
            parentSv.Measure(new System.Windows.Size(300, 300));
            parentSv.Arrange(new System.Windows.Rect(0, 0, 300, 300));
            parentSv.UpdateLayout();

            // Inner child of ScrollViewer is detected as being inside a scroll container
            bool isOverChildSv = SmoothPhysicsScrollBehavior.IsOverNestedScrollContainer(innerChild, parentSv);
            Assert.True(isOverChildSv);

            // RichTextBox (Notepad editor) inside parentSv is detected as a scroll container
            var richTextBox = new RichTextBox
            {
                Width = 100,
                Height = 100,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            parentSv.Content = richTextBox;
            bool isOverRichText = SmoothPhysicsScrollBehavior.IsOverNestedScrollContainer(richTextBox, parentSv);
            Assert.True(isOverRichText);

            // Element with no nested scrollable container returns false
            var outsideElement = new Border();
            parentSv.Content = outsideElement;
            bool noNestedScroll = SmoothPhysicsScrollBehavior.IsOverNestedScrollContainer(outsideElement, parentSv);
            Assert.False(noNestedScroll);
        });
    }

    [Fact]
    public void ResetOffset_SetsScrollOffsetAndCancelsMomentum_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var sv = new ScrollViewer { Width = 300, Height = 300 };
            var content = new Border { Width = 300, Height = 1000 };
            sv.Content = content;

            var window = new Window
            {
                Width = 300,
                Height = 300,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                // Start an active spring scroll, then verify ResetOffset cancels it cleanly
                sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.False(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                SmoothPhysicsScrollBehavior.ResetOffset(sv, 250.0);
                sv.UpdateLayout();
                Assert.Equal(250.0, sv.VerticalOffset);
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                SmoothPhysicsScrollBehavior.ResetOffset(sv, 0.0);
                sv.UpdateLayout();
                Assert.Equal(0.0, sv.VerticalOffset);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NestedScrollBarThumbDrag_DoesNotDisableParentContentHitTesting_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var parentSv = new ScrollViewer
            {
                Width = 300,
                Height = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible
            };
            var childSv = new ScrollViewer
            {
                Width = 150,
                Height = 150,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = new Border { Width = 150, Height = 500 }
            };
            var host = new Grid { Width = 300, Height = 800 };
            host.Children.Add(childSv);
            parentSv.Content = host;

            var window = new Window
            {
                Width = 300,
                Height = 300,
                ShowInTaskbar = false,
                Content = parentSv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(parentSv, true);

                var childScrollBar = childSv.Template.FindName("PART_VerticalScrollBar", childSv) as ScrollBar;
                var childThumb = AutoHideScrollBehavior.FindChild<Thumb>(childScrollBar!);
                Assert.NotNull(childThumb);

                childThumb!.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });

                Assert.True(host.IsHitTestVisible);
                Assert.Null(host.CacheMode);

                var parentScrollBar = parentSv.Template.FindName("PART_VerticalScrollBar", parentSv) as ScrollBar;
                var parentThumb = AutoHideScrollBehavior.FindChild<Thumb>(parentScrollBar!);
                Assert.NotNull(parentThumb);

                parentThumb!.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                Assert.False(host.IsHitTestVisible);

                parentThumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Assert.True(host.IsHitTestVisible);

                SmoothPhysicsScrollBehavior.SetIsEnabled(parentSv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void UnloadAndReload_PreservesScrollInterceptionAndClearsScrollState_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 1000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };
            var host = new Grid();
            host.Children.Add(sv);

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = host
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheelBefore = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheelBefore);
                Assert.True(wheelBefore.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.False(content.IsHitTestVisible);

                // Unload (e.g. tab or view switch) must stop active scroll & restore hit-testing
                host.Children.Clear();
                host.UpdateLayout();
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                // Reload must still intercept wheel events cleanly
                host.Children.Add(sv);
                host.UpdateLayout();

                var wheelAfter = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheelAfter);
                Assert.True(wheelAfter.Handled);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void VisibilityCollapsedScrollViewer_SuspendsScrollAndResumesWhenVisible_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 1000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheelStart = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheelStart);
                Assert.True(wheelStart.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                sv.Visibility = Visibility.Collapsed;
                sv.UpdateLayout();
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                sv.Visibility = Visibility.Visible;
                sv.UpdateLayout();
                var wheelResume = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheelResume);
                Assert.True(wheelResume.Handled);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void CollapsedListBox_AttachesSmoothScrollWhenShown_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var listBox = new ListBox
            {
                Width = 260,
                Height = 120,
                Visibility = Visibility.Collapsed
            };
            for (int i = 0; i < 20; i++)
            {
                listBox.Items.Add($"Item {i}");
            }
            ScrollViewer.SetCanContentScroll(listBox, true);
            SmoothPhysicsScrollBehavior.SetIsEnabled(listBox, true);

            var window = new Window
            {
                Width = 300,
                Height = 200,
                ShowInTaskbar = false,
                Content = listBox
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                listBox.Visibility = Visibility.Visible;
                listBox.UpdateLayout();

                var innerSv = AutoHideScrollBehavior.FindChild<ScrollViewer>(listBox);
                Assert.NotNull(innerSv);
                Assert.False(ScrollViewer.GetCanContentScroll(innerSv!));

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                innerSv!.RaiseEvent(wheel);
                Assert.True(wheel.Handled);

                SmoothPhysicsScrollBehavior.SetIsEnabled(listBox, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ResetOffset_NonFiniteValues_ClampsWithoutCorruptingState_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 100 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                SmoothPhysicsScrollBehavior.ResetOffset(sv, double.PositiveInfinity);
                Assert.Equal(0.0, sv.VerticalOffset);

                SmoothPhysicsScrollBehavior.ResetOffset(sv, double.NaN);
                Assert.Equal(0.0, sv.VerticalOffset);

                content.Height = 1000;
                sv.UpdateLayout();

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ThumbDragWithinCacheSettleWindow_DisablesHitTestingDuringDrag_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 1000 };
            var sv = new ScrollViewer
            {
                Width = 300,
                Height = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = content
            };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                // Start wheel scroll then immediately cancel momentum
                sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                SmoothPhysicsScrollBehavior.CancelMomentum(sv);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                // Starting a thumb drag inside the 500ms settle window must re-disable hit-testing
                var scrollBar = sv.Template.FindName("PART_VerticalScrollBar", sv) as ScrollBar;
                var thumb = AutoHideScrollBehavior.FindChild<Thumb>(scrollBar!);
                Assert.NotNull(thumb);

                thumb!.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                Assert.False(content.IsHitTestVisible);

                thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Assert.True(content.IsHitTestVisible);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ExternalScrollDuringActiveSpring_YieldsMomentumAndKeepsTargetOffset_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 1000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
                sv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                // External navigation (e.g. ScrollIntoView / PageDown) must cancel active spring and stick
                sv.ScrollToVerticalOffset(400.0);
                sv.UpdateLayout();

                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Equal(400.0, sv.VerticalOffset);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void WheelScroll_ThroughRealRenderFramesAndLayout_CompletesFullStep_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 2000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetStepSize(sv, 76.0);
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                int scrollChangedCount = 0;
                sv.ScrollChanged += (_, e) =>
                {
                    if (e.VerticalChange != 0) scrollChangedCount++;
                };

                bool timedOut = false;
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5)
                };
                timeout.Tick += (_, _) =>
                {
                    timedOut = true;
                    frame.Continue = false;
                };

                void OnRenderCheck(object? sender, EventArgs args)
                {
                    if (!SmoothPhysicsScrollBehavior.IsScrolling)
                    {
                        frame.Continue = false;
                    }
                }

                System.Windows.Media.CompositionTarget.Rendering += OnRenderCheck;
                timeout.Start();
                try
                {
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    System.Windows.Media.CompositionTarget.Rendering -= OnRenderCheck;
                }

                Assert.False(timedOut);
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.True(scrollChangedCount >= 2, $"Expected multi-frame layout updates, got {scrollChangedCount}");
                Assert.True(sv.VerticalOffset >= 25.0, $"Expected full wheel step (>=25 DIPs), got {sv.VerticalOffset}");
                Assert.True(content.IsHitTestVisible);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ExternalScrollAfterRenderFrameAndLayout_YieldsMomentumAndKeepsTargetOffset_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 2000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetStepSize(sv, 76.0);
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);

                bool timedOut = false;
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5)
                };
                timeout.Tick += (_, _) =>
                {
                    timedOut = true;
                    frame.Continue = false;
                };

                void OnScrollCheck(object sender, ScrollChangedEventArgs args)
                {
                    if (sv.VerticalOffset >= 5.0 || !SmoothPhysicsScrollBehavior.IsScrolling)
                    {
                        frame.Continue = false;
                    }
                }

                sv.ScrollChanged += OnScrollCheck;
                timeout.Start();
                try
                {
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    sv.ScrollChanged -= OnScrollCheck;
                }

                Assert.False(timedOut);
                Assert.True(sv.VerticalOffset >= 5.0, $"Expected spring to advance past initial layout pass, got {sv.VerticalOffset}");
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                // Genuine external navigation mid-flight must cancel spring and stick
                sv.ScrollToVerticalOffset(400.0);
                sv.UpdateLayout();

                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Equal(400.0, sv.VerticalOffset);
                Assert.True(content.IsHitTestVisible);
                Assert.Null(content.CacheMode);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NestedScrollViewerScrollChanged_DoesNotCancelParentActiveSpring_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var childSv = new ScrollViewer
            {
                Width = 200,
                Height = 100,
                Content = new Border { Width = 200, Height = 400 }
            };
            var parentPanel = new StackPanel { Width = 300, Height = 1200 };
            parentPanel.Children.Add(childSv);
            var parentSv = new ScrollViewer { Width = 300, Height = 200, Content = parentPanel };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = parentSv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(parentSv, true);

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                parentSv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                childSv.ScrollToVerticalOffset(120.0);
                childSv.UpdateLayout();

                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                SmoothPhysicsScrollBehavior.SetIsEnabled(parentSv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TwoScrollingViewers_UnloadingOneKeepsIsScrollingTrueUntilSecondStops_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var sv1 = new ScrollViewer { Width = 200, Height = 150, Content = new Border { Width = 200, Height = 800 } };
            var sv2 = new ScrollViewer { Width = 200, Height = 150, Content = new Border { Width = 200, Height = 800 } };
            var host = new StackPanel();
            host.Children.Add(sv1);
            host.Children.Add(sv2);

            var window = new Window
            {
                Width = 240,
                Height = 360,
                ShowInTaskbar = false,
                Content = host
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv1, true);
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv2, true);

                sv1.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                sv2.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                host.Children.Remove(sv1);
                host.UpdateLayout();
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                SmoothPhysicsScrollBehavior.ResetOffset(sv2, 100.0);
                sv2.UpdateLayout();
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Equal(100.0, sv2.VerticalOffset);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv1, false);
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv2, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RadioStationDialog_SearchAndCategories_InterceptWheelAcrossTabs_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var dlg = new RadioStationDialog
            {
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000
            };
            dlg.Setup("ambient");

            for (int i = 0; i < 20; i++)
            {
                dlg.RadioSearchResults.Add(new RadioSearchResultItem
                {
                    Name = $"Station {i}",
                    Subtitle = "Ambient",
                    BitrateDisplay = "128 kbps",
                    ResolvedStreamUrl = $"https://example.com/{i}",
                    StationUuid = $"id-{i}",
                    BitrateKbps = 128
                });
            }
            dlg.ResultsHeadingRow.Visibility = Visibility.Visible;
            dlg.RadioSearchResultsBorder.Visibility = Visibility.Visible;
            dlg.RadioEmptyStatePanel.Visibility = Visibility.Collapsed;

            dlg.Show();
            dlg.UpdateLayout();

            try
            {
                var searchSv = AutoHideScrollBehavior.FindChild<ScrollViewer>(dlg.RadioSearchResultsList);
                Assert.NotNull(searchSv);
                Assert.True(searchSv!.ScrollableHeight > 0);

                var searchWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                searchSv.RaiseEvent(searchWheel);
                Assert.True(searchWheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                // Switch to Categories panel: Search scroll suspends cleanly
                dlg.RadioSearchPanel.Visibility = Visibility.Collapsed;
                dlg.RadioCategoriesPanel.Visibility = Visibility.Visible;
                for (int i = 0; i < 16; i++)
                {
                    dlg.CategoryViewModel.Categories.Add(new RadioCategoryItemViewModel(
                        new RadioCategory { Id = $"test-cat-{i}", DisplayName = $"Category {i}" },
                        stationCount: i));
                }
                dlg.UpdateLayout();
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);

                DependencyObject? node = dlg.CategoriesItemsControl;
                ScrollViewer? catSv = null;
                while (node != null && catSv == null)
                {
                    node = System.Windows.Media.VisualTreeHelper.GetParent(node);
                    catSv = node as ScrollViewer;
                }
                Assert.NotNull(catSv);
                Assert.True(catSv!.ScrollableHeight > 0);

                var catWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                catSv.RaiseEvent(catWheel);
                Assert.True(catWheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);
            }
            finally
            {
                dlg.Close();
            }

            Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
        });
    }

    [Fact]
    public void WheelScroll_FollowUpImmediatelyAfterSettleBeforeLayout_DoesNotCancelNewSpring_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 2000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                // Use fractional StepSize so final settle always queues a layout change from Math.Floor(inBounds) -> inBounds
                SmoothPhysicsScrollBehavior.SetStepSize(sv, 75.6);
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                var wheel1 = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheel1);
                Assert.True(wheel1.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                bool secondWheelSent = false;
                bool timedOut = false;
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5)
                };
                timeout.Tick += (_, _) =>
                {
                    timedOut = true;
                    frame.Continue = false;
                };

                void OnRenderCheck(object? sender, EventArgs args)
                {
                    if (!SmoothPhysicsScrollBehavior.IsScrolling)
                    {
                        if (!secondWheelSent)
                        {
                            secondWheelSent = true;
                            var wheel2 = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                            {
                                RoutedEvent = UIElement.PreviewMouseWheelEvent
                            };
                            sv.RaiseEvent(wheel2);
                            Assert.True(wheel2.Handled);
                            Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);
                        }
                        else
                        {
                            frame.Continue = false;
                        }
                    }
                }

                System.Windows.Media.CompositionTarget.Rendering += OnRenderCheck;
                timeout.Start();
                try
                {
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    System.Windows.Media.CompositionTarget.Rendering -= OnRenderCheck;
                }

                Assert.False(timedOut);
                Assert.True(secondWheelSent);
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.True(sv.VerticalOffset >= 120.0, $"Expected two full wheel steps (>=120 DIPs), got {sv.VerticalOffset}");

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TouchpadSubDetentStream_ThroughRealRenderFramesAndLayout_AccumulatesFullDistance_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 2000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                // Send 20 sub-detent events of -1 (0.8 DIPs each = 16.0 DIPs) across render frames
                // without waiting for layout between events, then 4 events of -15 (12.0 DIPs each = 48.0 DIPs).
                int smallRemaining = 20;
                int mediumRemaining = 4;
                bool timedOut = false;
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5)
                };
                timeout.Tick += (_, _) =>
                {
                    timedOut = true;
                    frame.Continue = false;
                };

                void OnRenderTick(object? sender, EventArgs args)
                {
                    if (smallRemaining > 0)
                    {
                        smallRemaining--;
                        sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -1)
                        {
                            RoutedEvent = UIElement.PreviewMouseWheelEvent
                        });
                    }
                    else if (mediumRemaining > 0)
                    {
                        mediumRemaining--;
                        sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -15)
                        {
                            RoutedEvent = UIElement.PreviewMouseWheelEvent
                        });
                    }
                    else if (!SmoothPhysicsScrollBehavior.IsScrolling)
                    {
                        frame.Continue = false;
                    }
                }

                System.Windows.Media.CompositionTarget.Rendering += OnRenderTick;
                timeout.Start();
                try
                {
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    System.Windows.Media.CompositionTarget.Rendering -= OnRenderTick;
                }

                Assert.False(timedOut);
                Assert.True(sv.VerticalOffset >= 60.0, $"Expected accumulated sub-detent distance (~64 DIPs), got {sv.VerticalOffset}");

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ListBoxWithCollapsedInitialVisibility_ThroughRealRenderFramesAndLayout_ScrollsSmoothly_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var listBox = new ListBox
            {
                Width = 260,
                Height = 140,
                Visibility = Visibility.Collapsed
            };
            for (int i = 0; i < 40; i++)
            {
                listBox.Items.Add(new Border { Height = 32, Width = 220 });
            }
            VirtualizingPanel.SetIsVirtualizing(listBox, true);
            VirtualizingPanel.SetVirtualizationMode(listBox, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(listBox, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(listBox, true);
            SmoothPhysicsScrollBehavior.SetStepSize(listBox, 76.0);
            SmoothPhysicsScrollBehavior.SetIsEnabled(listBox, true);

            var window = new Window
            {
                Width = 300,
                Height = 200,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = listBox
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                listBox.Visibility = Visibility.Visible;
                listBox.UpdateLayout();

                var innerSv = AutoHideScrollBehavior.FindChild<ScrollViewer>(listBox);
                Assert.NotNull(innerSv);
                Assert.True(innerSv!.ScrollableHeight > 100.0);

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                innerSv.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                bool timedOut = false;
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5)
                };
                timeout.Tick += (_, _) =>
                {
                    timedOut = true;
                    frame.Continue = false;
                };

                void OnRenderCheck(object? sender, EventArgs args)
                {
                    if (!SmoothPhysicsScrollBehavior.IsScrolling)
                    {
                        frame.Continue = false;
                    }
                }

                System.Windows.Media.CompositionTarget.Rendering += OnRenderCheck;
                timeout.Start();
                try
                {
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    System.Windows.Media.CompositionTarget.Rendering -= OnRenderCheck;
                }

                Assert.False(timedOut);
                Assert.True(innerSv.VerticalOffset >= 25.0, $"Expected ListBox smooth scroll >= 25 DIPs, got {innerSv.VerticalOffset}");

                SmoothPhysicsScrollBehavior.SetIsEnabled(listBox, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TouchpadReversalAndResetBeforeLayout_DoesNotJumpToStaleOffset_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var content = new Border { Width = 300, Height = 2000 };
            var sv = new ScrollViewer { Width = 300, Height = 200, Content = content };

            var window = new Window
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                // Sub-detent scroll down queues ScrollToVerticalOffset(12.0) while VerticalOffset is still 0.0
                sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -15)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                });

                // Immediate sub-detent reversal back to 0.0 before layout runs must cancel the queued 12.0
                sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 15)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                });

                sv.UpdateLayout();
                Assert.Equal(0.0, sv.VerticalOffset);

                // Same scenario with ResetOffset(0.0) before layout runs
                sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -15)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                });
                SmoothPhysicsScrollBehavior.ResetOffset(sv, 0.0);

                sv.UpdateLayout();
                Assert.Equal(0.0, sv.VerticalOffset);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GlobalEnableSmoothScrollingSetting_TogglesPhysicsAndCacheLive_OnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            bool originalSetting = SettingsService.Instance.Current.EnableSmoothScrolling;
            var content = new Border { Width = 300, Height = 1000 };
            var sv = new ScrollViewer { Width = 300, Height = 300, Content = content };

            var window = new Window
            {
                Width = 300,
                Height = 300,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000,
                Content = sv
            };
            window.Show();
            window.UpdateLayout();

            try
            {
                SettingsService.Instance.Current.EnableSmoothScrolling = true;
                SettingsService.Instance.NotifyChanged(nameof(AppSettings.EnableSmoothScrolling));
                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, true);

                // Physics scroll engages when enabled
                var wheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(wheelArgs);
                Assert.True(wheelArgs.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Null(content.CacheMode);

                // Reset momentum, then turn setting off: mouse wheel uses direct fallback scroll with no GPU cache,
                // while Precision Touchpad sub-detents pass straight through to WPF.
                SmoothPhysicsScrollBehavior.ResetOffset(sv, 0.0);
                SettingsService.Instance.Current.EnableSmoothScrolling = false;
                SettingsService.Instance.NotifyChanged(nameof(AppSettings.EnableSmoothScrolling));

                var standardWheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(standardWheelArgs);
                sv.UpdateLayout();
                Assert.True(standardWheelArgs.Handled);
                Assert.True(sv.VerticalOffset > 0.0);
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Null(content.CacheMode);
                Assert.Same(Transform.Identity, content.RenderTransform);

                var touchpadWheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -15)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(touchpadWheelArgs);
                Assert.False(touchpadWheelArgs.Handled);
                Assert.False(SmoothPhysicsScrollBehavior.IsScrolling);
                Assert.Null(content.CacheMode);

                // Re-enabling restores physics scrolling without re-attaching XAML
                SettingsService.Instance.Current.EnableSmoothScrolling = true;
                SettingsService.Instance.NotifyChanged(nameof(AppSettings.EnableSmoothScrolling));
                var restoredWheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                };
                sv.RaiseEvent(restoredWheelArgs);
                Assert.True(restoredWheelArgs.Handled);
                Assert.True(SmoothPhysicsScrollBehavior.IsScrolling);

                SmoothPhysicsScrollBehavior.SetIsEnabled(sv, false);
            }
            finally
            {
                SettingsService.Instance.Current.EnableSmoothScrolling = originalSetting;
                SettingsService.Instance.NotifyChanged(nameof(AppSettings.EnableSmoothScrolling));
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(200.0, 3, 48.0)]     // Small widget clamped to floor
    [InlineData(800.0, 3, 52.0)]     // Laptop viewport 6.5%
    [InlineData(1032.0, 3, 67.08)]   // 1080p viewport (~1 tile grid unit)
    [InlineData(2160.0, 3, 84.0)]    // 4K @ 100% clamped to ceiling
    [InlineData(800.0, 6, 104.0)]    // Respects Windows WheelScrollLines multiplier
    [InlineData(800.0, -1, 680.0)]   // Respects Windows "One screen at a time"
    public void CalculateFallbackNotchStep_ClampsViewportAndScalesWithSystemLines(
        double viewportHeight,
        int wheelScrollLines,
        double expectedStep)
    {
        double step = SmoothPhysicsScrollBehavior.CalculateFallbackNotchStep(viewportHeight, wheelScrollLines);
        Assert.Equal(expectedStep, step, 3);
    }
}

