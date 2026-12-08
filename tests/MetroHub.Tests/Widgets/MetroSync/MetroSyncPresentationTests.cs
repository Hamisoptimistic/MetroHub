using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Common;
using MetroHub.Core.Models;
using MetroHub.Presentation.Dialogs;
using MetroHub.Tests.Widgets.MetroSync.TestKit;
using MetroHub.Widgets;
using MetroHub.Widgets.Catalog.MetroSync;
using MetroHub.Widgets.Catalog.MetroSync.Models;
using MetroHub.Widgets.Catalog.MetroSync.Services;
using MetroHub.Widgets.Registry;
using Xunit;

namespace MetroHub.Tests.Widgets.MetroSync;

[Collection("MetroSyncTests")]
public sealed class MetroSyncPresentationTests
{
    private static TelegramHttpTransport Http(FakeTelegramServer server, HttpClient client) =>
        new(client, server.BaseAddress, FakeTelegramServer.Token, allowInsecureLoopbackForTests: true);

    [Fact]
    public void WidgetRegistry_MetroSync_IsConfiguredWith8x10Only()
    {
        Assert.True(WidgetRegistry.TryGet("metrosync", out var def));
        Assert.NotNull(def);
        Assert.Equal("metrosync", def.Id);
        Assert.Equal("MetroSync", def.DisplayName);
        Assert.Equal(typeof(MetroSyncWidgetViewModel), def.ViewModelType);
        Assert.Equal(typeof(MetroSyncWidgetView), def.ViewType);

        // Strict 8x10 requirement: exactly 1 allowed size = WidgetSize.Full (8x10)
        Assert.Single(def.AllowedSizes);
        Assert.Equal(WidgetSize.Full, def.AllowedSizes[0]);
        Assert.Equal(8, def.AllowedSizes[0].SpanX);
        Assert.Equal(10, def.AllowedSizes[0].SpanY);
        Assert.Equal(WidgetSize.Full, def.DefaultSize);

        var tile = new TileModel
        {
            Id = Guid.NewGuid().ToString("N"),
            TargetPath = "metrosync",
            TileType = TileType.Widget,
            SpanX = 8,
            SpanY = 10
        };

        var vm = def.CreateViewModel(tile);
        Assert.NotNull(vm);
        Assert.IsType<MetroSyncWidgetViewModel>(vm);

        var syncVm = (MetroSyncWidgetViewModel)vm;
        Assert.Single(syncVm.AllowedSizes);
        Assert.Equal(WidgetSize.Full, syncVm.AllowedSizes[0]);
    }

    [Fact]
    public void FilePayloadItem_FileSizeDisplay_FormatsBytesCorrectly()
    {
        var itemNull = new FilePayloadItem { FileSize = null };
        Assert.Equal(string.Empty, itemNull.FileSizeDisplay); // null FileSize now returns empty string, not "0 B"
        Assert.False(itemNull.HasError);
        Assert.False(itemNull.IsDownloaded);

        var itemBytes = new FilePayloadItem { FileSize = 512 };
        Assert.Equal("512 B", itemBytes.FileSizeDisplay);

        var itemKb = new FilePayloadItem { FileSize = 4096 };
        Assert.Equal("4 KB", itemKb.FileSizeDisplay);

        var itemMb = new FilePayloadItem { FileSize = 2_200_000 };
        Assert.Equal("2.1 MB", itemMb.FileSizeDisplay);

        itemMb.ErrorMessage = "Too large for bot download (20 MB limit)";
        Assert.True(itemMb.HasError);
    }

    [Fact]
    public void TextPayloadItem_HasUrl_AccuratelyDetectsUrls()
    {
        var plain = new TextPayloadItem { Text = "Hello, world! Just some text." };
        Assert.False(plain.HasUrl);
        Assert.Null(plain.FirstUrl);

        var withUrl = new TextPayloadItem { Text = "Check out https://github.com/microsoft/wpf for details" };
        Assert.True(withUrl.HasUrl);
        Assert.Equal("https://github.com/microsoft/wpf", withUrl.FirstUrl);
    }

    [Fact]
    public async Task PairingService_WaitForCandidateSenderAsync_DiscoversSenderWithoutPin()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var options = new MetroSyncPairingOptions
        {
            PollTimeoutSeconds = 1,
            PollDelay = TimeSpan.FromMilliseconds(10)
        };
        var service = new MetroSyncPairingService(MetroSyncSecurity.Default, TimeProvider.System, options);

        const long ignoredUserId = 111111;
        const long targetUserId = 222222;

        var ignoredSet = new HashSet<long> { ignoredUserId };

        var discoveryTask = service.WaitForCandidateSenderAsync(transport, ignoredSet, CancellationToken.None);

        // Enqueue message from ignored user first
        server.Enqueue(UpdateBuilder.Text(fromId: ignoredUserId, text: "/start", chatType: "private"));

        // Enqueue message from target user
        server.Enqueue(UpdateBuilder.Text(fromId: targetUserId, text: "/start", chatType: "private"));

        var candidate = await discoveryTask;

        Assert.NotNull(candidate);
        Assert.Equal(targetUserId, candidate.UserId);
        Assert.Equal("T", candidate.FirstName);
        Assert.Equal("T", candidate.DisplayName);
    }

    [Fact]
    public void MetroSyncWidgetView_InitializesWithoutMissingResources()
    {
        WpfTestHost.RunSta(() =>
        {
            var view = new MetroSyncWidgetView();
            Assert.NotNull(view);
            Assert.IsAssignableFrom<FrameworkElement>(view);
            Assert.NotNull(view.FindName("FeedScrollViewer"));
            Assert.NotNull(view.FindName("HeaderMenuButton"));
            Assert.NotNull(view.FindName("UnpairedPanel"));
        });
    }

    [Fact]
    public void MetroSyncSetupDialog_InitializesWithoutMissingResources()
    {
        WpfTestHost.RunSta(() =>
        {
            var dialog = new MetroSyncSetupDialog();
            Assert.NotNull(dialog);
            Assert.IsAssignableFrom<Window>(dialog);
            Assert.IsAssignableFrom<MetroDialog>(dialog);
            Assert.Equal("Connect MetroSync", dialog.Title);

            // Verify ProgressRing IsIndeterminate is false by default (never hardcoded to true)
            var ring = dialog.FindName("PollingProgressRing") as Wpf.Ui.Controls.ProgressRing;
            Assert.NotNull(ring);
            Assert.False(ring.IsIndeterminate);

            // Verify masked token input and 6-digit PIN UI controls exist
            Assert.IsType<Wpf.Ui.Controls.PasswordBox>(dialog.FindName("BotTokenInput"));
            Assert.IsType<ItemsControl>(dialog.FindName("PinDigitsList"));
            Assert.IsType<Button>(dialog.FindName("CopyCodeButton"));

            // Verify state preservation across app deactivations / deep links
            Assert.False(dialog.DismissOnDeactivate);
        });
    }

    [Fact]
    public void MetroSyncTemplates_InstantiatesDataTemplatesForPayloadTypes()
    {
        WpfTestHost.RunSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/MetroHub;component/Widgets/Catalog/MetroSync/MetroSyncTemplates.xaml", UriKind.Absolute)
            };

            var textKey = new DataTemplateKey(typeof(TextPayloadItem));
            var imageKey = new DataTemplateKey(typeof(ImagePayloadItem));
            var fileKey = new DataTemplateKey(typeof(FilePayloadItem));

            Assert.True(dict.Contains(textKey));
            Assert.True(dict.Contains(imageKey));
            Assert.True(dict.Contains(fileKey));

            var textTemplate = dict[textKey] as DataTemplate;
            var imageTemplate = dict[imageKey] as DataTemplate;
            var fileTemplate = dict[fileKey] as DataTemplate;

            Assert.NotNull(textTemplate);
            Assert.NotNull(imageTemplate);
            Assert.NotNull(fileTemplate);

            var textContent = textTemplate.LoadContent() as Grid;
            var imageContent = imageTemplate.LoadContent() as Grid;
            var fileContent = fileTemplate.LoadContent() as Grid;

            Assert.NotNull(textContent);
            Assert.NotNull(imageContent);
            Assert.NotNull(fileContent);

            var textBorder = (Border)textContent.Children[0];
            Assert.NotNull(textBorder.ContextMenu);
            var textHeaders = textBorder.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            Assert.Contains("Copy text", textHeaders);
            Assert.Contains("Open link", textHeaders);
            Assert.Contains("Copy link", textHeaders);

            var imageBorder = (Border)imageContent.Children[0];
            Assert.NotNull(imageBorder.ContextMenu);
            var imageHeaders = imageBorder.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            Assert.Contains("Open", imageHeaders);
            Assert.Contains("Save as...", imageHeaders);
            Assert.Contains("Copy image", imageHeaders);
            Assert.Contains("Copy caption", imageHeaders);

            var fileBorder = (Border)fileContent.Children[0];
            Assert.NotNull(fileBorder.ContextMenu);
            var fileHeaders = fileBorder.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            Assert.Contains("Open", fileHeaders);
            Assert.Contains("Show in folder", fileHeaders);
            Assert.Contains("Save as...", fileHeaders);
            Assert.Contains("Copy file name", fileHeaders);
        });
    }

    [Fact]
    public async Task TelegramHttpTransport_GetBotPhotoBytesAsync_FetchesBotAvatarViaChatPhoto()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        const string botUsername = "samplebot";
        byte[] expectedBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]; // PNG header
        server.AddFile("bot_avatar_file", expectedBytes);
        server.SetChatPhoto(botUsername, "bot_avatar_file");

        var actualBytes = await transport.GetBotPhotoBytesAsync(botUsername, 999888, CancellationToken.None);

        Assert.NotNull(actualBytes);
        Assert.Equal(expectedBytes, actualBytes);
    }

    [Fact]
    public async Task TelegramHttpTransport_GetBotPhotoBytesAsync_ReturnsNullWhenNoPhoto()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var actualBytes = await transport.GetBotPhotoBytesAsync("botwithoutphoto", 111222, CancellationToken.None);

        Assert.Null(actualBytes);
    }

    [Fact]
    public async Task TelegramHttpTransport_GetUserProfilePhotoBytesAsync_FetchesAvatarBytesCorrectly()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        const long userId = 444555;
        byte[] expectedBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]; // PNG header
        server.AddFile("avatar_444555", expectedBytes);
        server.SetUserProfilePhoto(userId, "avatar_444555");

        var actualBytes = await transport.GetUserProfilePhotoBytesAsync(userId, CancellationToken.None);

        Assert.NotNull(actualBytes);
        Assert.Equal(expectedBytes, actualBytes);
    }

    [Fact]
    public async Task TelegramHttpTransport_GetUserProfilePhotoBytesAsync_ReturnsNullWhenNoPhoto()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        const long userIdWithoutPhoto = 777888;
        var actualBytes = await transport.GetUserProfilePhotoBytesAsync(userIdWithoutPhoto, CancellationToken.None);

        Assert.Null(actualBytes);
    }

    [Fact]
    public void MetroSyncSetupDialog_NavigationButtons_TransitionBetweenIntroTokenAndManualStates()
    {
        WpfTestHost.RunSta(() =>
        {
            var dialog = new MetroSyncSetupDialog();
            var introPanel = (FrameworkElement)dialog.FindName("IntroPanel");
            var wizardPanel = (FrameworkElement)dialog.FindName("WizardPanel");
            var state4Panel = (FrameworkElement)dialog.FindName("State4Panel");
            var manualBtn = (Button)dialog.FindName("ManualIdToggleButton");
            var introNextBtn = (Button)dialog.FindName("IntroNextButton");

            // Initial Intro state
            Assert.Equal(Visibility.Visible, introPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, wizardPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, manualBtn.Visibility);

            // Click Next -> TokenEntry
            introNextBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Collapsed, introPanel.Visibility);
            Assert.Equal(Visibility.Visible, wizardPanel.Visibility);
            Assert.Equal(Visibility.Visible, manualBtn.Visibility);
            Assert.Equal(Visibility.Collapsed, state4Panel.Visibility);

            // Click "Enter user ID manually" -> ManualEntry (link collapses)
            manualBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Visible, state4Panel.Visibility);
            Assert.Equal(Visibility.Collapsed, manualBtn.Visibility);
        });
    }

    [Fact]
    public void MetroSyncWidgetView_HeaderAvatar_UpdatesWithPairedStateAndProfileFile()
    {
        WpfTestHost.RunSta(() =>
        {
            using var sandbox = new WidgetTestSandbox();
            var tile = new TileModel
            {
                Id = Guid.NewGuid().ToString("N"),
                TargetPath = "metrosync",
                TileType = TileType.Widget,
                SpanX = 8,
                SpanY = 10
            };
            using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);
            var view = new MetroSyncWidgetView
            {
                DataContext = vm
            };

            var headerBorder = view.FindName("HeaderAvatarBorder") as FrameworkElement;
            var headerImage = view.FindName("HeaderAvatarImage") as Image;
            Assert.NotNull(headerBorder);
            Assert.NotNull(headerImage);

            // 1. Initially unpaired -> avatar image collapsed
            Assert.Equal(Visibility.Collapsed, headerImage.Visibility);

            // 2. Create profile.jpg in sandbox
            Directory.CreateDirectory(Path.GetDirectoryName(vm.ProfilePhotoPath)!);
            var bmpSource = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmpSource));
            using (var fs = File.Create(vm.ProfilePhotoPath))
            {
                encoder.Save(fs);
            }

            // 3. Mark VM as paired
            vm.IsPaired = true;

            // Now header avatar image must be visible automatically via property changed notification
            Assert.Equal(Visibility.Visible, headerImage.Visibility);
            Assert.NotNull(headerImage.Source);

            // 4. Mark VM as unpaired
            vm.IsPaired = false;

            // Header avatar image must be collapsed and cleared automatically
            Assert.Equal(Visibility.Collapsed, headerImage.Visibility);
            Assert.Null(headerImage.Source);
        });
    }

    [Fact]
    public void MetroSyncSetupDialog_SaveAndConnect_PersistsCredentialsAndDeletesStaleAvatarWhenNull()
    {
        WpfTestHost.RunSta(() =>
        {
            using var sandbox = new WidgetTestSandbox();
            var security = new MetroSyncSecurity(sandbox.Root);
            var profilePath = Path.Combine(sandbox.Root, "profile.jpg");

            Directory.CreateDirectory(sandbox.Root);
            File.WriteAllBytes(profilePath, [0x01, 0x02, 0x03, 0x04]);

            var dialog = new MetroSyncSetupDialog(null, security);
            dialog.SaveAndConnect("222222:DDDEEEFFF", 67890);

            Assert.True(security.TryLoadCredentials(out var credentials));
            Assert.Equal("222222:DDDEEEFFF", credentials.BotToken);
            Assert.Equal(67890, credentials.AllowedUserId);
            Assert.False(File.Exists(profilePath));
        });
    }

    [Fact]
    public async Task MetroSyncWidgetViewModel_DisconnectAsync_DeletesProfilePhoto()
    {
        using var sandbox = new WidgetTestSandbox();
        var tile = new TileModel
        {
            Id = Guid.NewGuid().ToString("N"),
            TargetPath = "metrosync",
            TileType = TileType.Widget,
            SpanX = 8,
            SpanY = 10
        };
        using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);

        Directory.CreateDirectory(Path.GetDirectoryName(vm.ProfilePhotoPath)!);
        File.WriteAllBytes(vm.ProfilePhotoPath, [0xFF, 0xD8, 0xFF]);
        Assert.True(File.Exists(vm.ProfilePhotoPath));

        await vm.DisconnectAsync();

        Assert.False(File.Exists(vm.ProfilePhotoPath));
        Assert.False(vm.IsPaired);
    }

    [Fact]
    public void MetroSyncWidgetView_InputLayout_IsConfiguredCorrectly()
    {
        WpfTestHost.RunSta(() =>
        {
            using var sandbox = new WidgetTestSandbox();
            var tile = new TileModel
            {
                Id = Guid.NewGuid().ToString("N"),
                TargetPath = "metrosync",
                TileType = TileType.Widget,
                SpanX = 8,
                SpanY = 10
            };
            using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);
            var view = new MetroSyncWidgetView
            {
                DataContext = vm
            };

            var window = new Window { Content = view, Width = 400, Height = 600 };
            window.Show();
            try
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);

                // 1. Verify ErrorToastPill is removed completely
                Assert.Null(view.FindName("ErrorToastPill"));
                Assert.Null(view.FindName("ErrorToastText"));

                // 2. Option A layout verification: InputPlaceholder margin = (2,0,0,0), InputTextBox padding = 0
                var placeholder = view.FindName("InputPlaceholder") as TextBlock;
                var textBox = view.FindName("InputTextBox") as TextBox;
                Assert.NotNull(placeholder);
                Assert.NotNull(textBox);
                Assert.Equal(new Thickness(2, 0, 0, 0), placeholder.Margin);
                Assert.Equal(new Thickness(0), textBox.Padding);

                // 3. Typing in InputTextBox clears any ErrorMessage
                vm.ErrorMessage = "Some error";
                textBox.Text = "H";
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                Assert.Null(vm.ErrorMessage);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MessageItem_TimeDisplay_FormatsLocalTimeCorrectly()
    {
        var itemDefault = new TextPayloadItem { Timestamp = DateTimeOffset.MinValue };
        Assert.Equal(string.Empty, itemDefault.TimeDisplay);

        var dto = new DateTimeOffset(2026, 11, 8, 14, 30, 0, TimeSpan.Zero);
        var itemWithTime = new TextPayloadItem { Timestamp = dto };
        Assert.NotEmpty(itemWithTime.TimeDisplay);
        Assert.Equal(dto.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture), itemWithTime.TimeDisplay);
    }

    [Fact]
    public void ImagePayloadItem_IsDownloaded_TracksLocalPathAndError()
    {
        using var sandbox = new WidgetTestSandbox();
        var imageItem = new ImagePayloadItem
        {
            FileId = "full_res_1280",
            ThumbnailFileId = "thumb_320",
            Caption = "wallpaper"
        };

        Assert.False(imageItem.IsDownloaded);
        Assert.False(imageItem.HasError);
        Assert.True(imageItem.HasCaption);

        var fakePath = Path.Combine(sandbox.Root, "photo_1.jpg");
        File.WriteAllBytes(fakePath, [0xFF, 0xD8, 0xFF]);

        imageItem.LocalPath = fakePath;
        Assert.True(imageItem.IsDownloaded);

        imageItem.ErrorMessage = "Failed to download";
        Assert.True(imageItem.HasError);
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_InitializesAsInteractiveWithDocument()
    {
        WpfTestHost.RunSta(() =>
        {
            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "Visit https://github.com/microsoft for code!"
            };

            Assert.True(tb.IsReadOnly);
            Assert.True(tb.IsDocumentEnabled);
            Assert.Equal("InteractiveControl", tb.Tag);
            Assert.NotNull(tb.Document);
            Assert.NotEmpty(tb.Document.Blocks);
        });
    }

    [Fact]
    public void MetroSyncBubbleGrid_SingleLineMessage_PacksTextAndTimeOnSameLine()
    {
        WpfTestHost.RunSta(() =>
        {
            var grid = new Grid();
            var textBlock = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "asdadasd",
                FontSize = 14,
                TrailingSpacerWidth = 28,
                Margin = new Thickness(-5, 0, -7, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var timeBlock = new TextBlock
            {
                Text = "17:08",
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };

            grid.Children.Add(textBlock);
            grid.Children.Add(timeBlock);

            grid.Measure(new Size(360, 600));

            Assert.True(grid.DesiredSize.Width < 200, $"Expected shrink-wrapped width < 200, but was {grid.DesiredSize.Width}");
            Assert.True(grid.DesiredSize.Height < 36, $"Expected single-line height < 36, but was {grid.DesiredSize.Height}");

            grid.Arrange(new Rect(0, 0, grid.DesiredSize.Width, grid.DesiredSize.Height));
            Assert.True(textBlock.RenderSize.Width > 0);
            Assert.True(timeBlock.RenderSize.Width > 0);
        });
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_TrailingSpacer_NotIncludedInSelectedCopyText()
    {
        WpfTestHost.RunSta(() =>
        {
            const string expected = "https://example.com/test";
            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = expected,
                TrailingSpacerWidth = 28
            };

            tb.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            tb.SelectAll();

            var dataObj = new DataObject(DataFormats.UnicodeText, tb.Selection.Text.TrimEnd('\r', '\n'));
            var args = new DataObjectCopyingEventArgs(dataObj, isDragDrop: false);
            tb.RaiseEvent(args);

            string copied = args.DataObject.GetData(DataFormats.UnicodeText) as string ?? string.Empty;
            Assert.Equal(expected, copied);
        });
    }

    [Fact]
    public void TextPayloadItem_FaviconImage_ObservesPropertyChanges()
    {
        var item = new TextPayloadItem { Text = "Visit https://google.com" };
        Assert.True(item.HasUrl);
        Assert.Null(item.FaviconImage);

        bool propertyChangedRaised = false;
        item.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(TextPayloadItem.FaviconImage))
            {
                propertyChangedRaised = true;
            }
        };

        var fakeBmp = BitmapSource.Create(
            1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
        fakeBmp.Freeze();

        item.FaviconImage = fakeBmp;
        Assert.True(propertyChangedRaised);
        Assert.NotNull(item.FaviconImage);
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_ShrinkWrapsShortTextWidth()
    {
        WpfTestHost.RunSta(() =>
        {
            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "asdadasd",
                FontSize = 14
            };

            tb.Measure(new Size(360, 600));

            // Must NOT stretch to 360px
            Assert.True(tb.DesiredSize.Width < 120, $"Expected shrink-wrap width < 120, but was {tb.DesiredSize.Width}");
            Assert.True(tb.DesiredSize.Height < 28, $"Expected single-line height < 28, but was {tb.DesiredSize.Height}");
        });
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_PinterestUrl_RendersFullUrlWithoutClipping()
    {
        WpfTestHost.RunSta(() =>
        {
            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "https://in.pinterest.com/",
                FontSize = 14
            };

            tb.Measure(new Size(340, 600));

            // Must fit on a single line and not wrap prematurely at "https://"
            Assert.True(tb.DesiredSize.Height < 25);
            Assert.True(tb.DesiredSize.Width > 140 && tb.DesiredSize.Width < 200);
        });
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_MultiUrl_ClickOpensSpecificClickedUrl()
    {
        WpfTestHost.RunSta(() =>
        {
            string? openedUrl = null;
            var cmd = new CommunityToolkit.Mvvm.Input.RelayCommand<object?>(p => openedUrl = p as string);

            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "First https://first.example.com and second https://second.example.com/path",
                LinkCommand = cmd
            };

            tb.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

            var paragraph = Assert.IsType<System.Windows.Documents.Paragraph>(tb.Document.Blocks.FirstBlock);
            var hyperlinks = paragraph.Inlines.OfType<System.Windows.Documents.Hyperlink>().ToList();
            Assert.Equal(2, hyperlinks.Count);

            hyperlinks[1].RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));

            Assert.Equal("https://second.example.com/path", openedUrl);
        });
    }

    [Fact]
    public void MetroSyncSetupDialog_HasNamedManualConnectButton()
    {
        WpfTestHost.RunSta(() =>
        {
            var dialog = new MetroSyncSetupDialog();
            Assert.IsType<Button>(dialog.FindName("ManualConnectButton"));
        });
    }

    [Fact]
    public void MetroSyncSetupDialog_PastingBotToken_ReplacesSelectionWithoutCrashing()
    {
        WpfTestHost.RunSta(() =>
        {
            var dialog = new MetroSyncSetupDialog();
            var input = Assert.IsType<Wpf.Ui.Controls.PasswordBox>(dialog.FindName("BotTokenInput"));

            input.Password = "old-value";
            input.Select(0, input.Password.Length);

            var data = new DataObject(DataFormats.UnicodeText, "123456:ABC-DEF_token\r\n");
            var args = new DataObjectPastingEventArgs(data, isDragDrop: false, DataFormats.UnicodeText);
            input.RaiseEvent(args);

            Assert.True(args.CommandCancelled);
            Assert.Equal("123456:ABC-DEF_token", input.Password);
        });
    }

    [Fact]
    public void MetroSyncSelectableTextBlock_MinimalTemplate_PreservesAppFontAndTightPadding()
    {
        WpfTestHost.RunSta(() =>
        {
            var appFont = Application.Current.TryFindResource("AppFontFamily") as FontFamily
                          ?? new FontFamily("Segoe UI");

            var tb = new MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock
            {
                Text = "This shit right here dude could be craz",
                FontFamily = appFont,
                FontSize = 14
            };

            tb.ApplyTemplate();
            tb.Measure(new Size(314, 600));
            tb.Arrange(new Rect(0, 0, tb.DesiredSize.Width, tb.DesiredSize.Height));
            tb.UpdateLayout();

            Assert.Equal(new Thickness(0), tb.Padding);
            Assert.Equal(appFont, tb.Document.FontFamily);
            Assert.Equal(TextAlignment.Left, tb.Document.TextAlignment);

            var startRect = tb.Document.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
            var endRect = tb.Document.ContentEnd.GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);

            Assert.True(startRect.X >= 0 && startRect.X <= 6.0, $"Expected left inset <= 6px, was {startRect.X}");
            Assert.Equal(startRect.Y, endRect.Y, precision: 1);
            Assert.True(tb.DesiredSize.Width - endRect.X <= 12.0,
                $"Expected right slack <= 12px, was {tb.DesiredSize.Width - endRect.X} (desired={tb.DesiredSize.Width}, endX={endRect.X}, startY={startRect.Y}, bottom={endRect.Bottom}, h={tb.DesiredSize.Height})");
        });
    }

    [Fact]
    public void MetroSyncTemplates_TextPayload_HasSymmetricLeftAndRightBubblePadding()
    {
        WpfTestHost.RunSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/MetroHub;component/Widgets/Catalog/MetroSync/MetroSyncTemplates.xaml", UriKind.Absolute)
            };

            var template = Assert.IsType<DataTemplate>(dict[new DataTemplateKey(typeof(TextPayloadItem))]);
            var root = Assert.IsType<Grid>(template.LoadContent());
            root.DataContext = new TextPayloadItem { Text = "asdasd", Timestamp = DateTimeOffset.Now };

            root.Measure(new Size(360, 600));
            root.Arrange(new Rect(0, 0, 360, root.DesiredSize.Height));
            root.UpdateLayout();

            var border = Assert.IsType<Border>(root.Children[0]);
            var stack = Assert.IsType<StackPanel>(border.Child);
            var bubbleGrid = Assert.IsType<Grid>(stack.Children[0]);
            var contentGrid = Assert.IsType<Grid>(bubbleGrid.Children[0]);
            var tb = Assert.IsType<MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock>(contentGrid.Children[1]);
            var timeBlock = Assert.IsType<TextBlock>(bubbleGrid.Children[1]);

            var firstChar = tb.Document.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
            var lastTextInline = ((System.Windows.Documents.Paragraph)tb.Document.Blocks.FirstBlock).Inlines
                .LastOrDefault(i => i is not System.Windows.Documents.InlineUIContainer);
            var lastChar = (lastTextInline?.ContentEnd ?? tb.Document.ContentEnd).GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);

            var textStartInBorder = tb.TranslatePoint(new Point(firstChar.X, 0), border).X;
            var textEndInBorder = tb.TranslatePoint(new Point(lastChar.X, 0), border).X;
            var timeStartInBorder = timeBlock.TranslatePoint(new Point(0, 0), border).X;
            var timeRightGap = border.ActualWidth - (timeStartInBorder + timeBlock.ActualWidth);
            var textToTimeGap = timeStartInBorder - textEndInBorder;

            Assert.InRange(textStartInBorder, 12.0, 14.0);
            Assert.InRange(timeRightGap, 12.0, 14.0);
            Assert.InRange(textToTimeGap, 6.0, 10.5);
        });
    }

    [Fact]
    public void MetroSyncTemplates_UrlPayload_HasExact8PxFaviconToTextGap()
    {
        WpfTestHost.RunSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/MetroHub;component/Widgets/Catalog/MetroSync/MetroSyncTemplates.xaml", UriKind.Absolute)
            };

            var template = Assert.IsType<DataTemplate>(dict[new DataTemplateKey(typeof(TextPayloadItem))]);
            var root = Assert.IsType<Grid>(template.LoadContent());
            root.DataContext = new TextPayloadItem { Text = "https://x.com/home", Timestamp = DateTimeOffset.Now };

            root.Measure(new Size(360, 600));
            root.Arrange(new Rect(0, 0, 360, root.DesiredSize.Height));
            root.UpdateLayout();

            var border = Assert.IsType<Border>(root.Children[0]);
            var stack = Assert.IsType<StackPanel>(border.Child);
            var bubbleGrid = Assert.IsType<Grid>(stack.Children[0]);
            var contentGrid = Assert.IsType<Grid>(bubbleGrid.Children[0]);
            var faviconBorder = Assert.IsType<Border>(contentGrid.Children[0]);
            var tb = Assert.IsType<MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock>(contentGrid.Children[1]);

            var firstChar = tb.Document.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
            var iconLeftInBorder = faviconBorder.TranslatePoint(new Point(0, 0), border).X;
            var iconRightInBorder = iconLeftInBorder + faviconBorder.ActualWidth;
            var textStartInBorder = tb.TranslatePoint(new Point(firstChar.X, 0), border).X;
            var iconToTextGap = textStartInBorder - iconRightInBorder;

            Assert.InRange(iconLeftInBorder, 12.5, 13.5);
            Assert.InRange(iconToTextGap, 7.5, 8.5);
        });
    }

    [Theory]
    [InlineData("https://x.com/Sayanth_rajith/status/2130281108642406873")]
    [InlineData("https://www.reddit.com/r/foss/comments/1ydxtue/autoscape_bing_wallpaper_alternative_but_h")]
    [InlineData("https://www.reddit.com/r/foss/comments/1ydxtue/autoscape_bing_wallpaper_alternative_but_how_do_i_set_it/")]
    public void MetroSyncTemplates_WrappedUrls_TimestampNeverOverlapsText(string urlText)
    {
        WpfTestHost.RunSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/MetroHub;component/Widgets/Catalog/MetroSync/MetroSyncTemplates.xaml", UriKind.Absolute)
            };

            var template = Assert.IsType<DataTemplate>(dict[new DataTemplateKey(typeof(TextPayloadItem))]);
            var root = Assert.IsType<Grid>(template.LoadContent());
            root.DataContext = new TextPayloadItem
            {
                Text = urlText,
                IsOutgoing = true,
                Timestamp = DateTimeOffset.Now
            };

            root.Measure(new Size(480, 600));
            root.Arrange(new Rect(0, 0, 480, root.DesiredSize.Height));
            root.UpdateLayout();

            var border = Assert.IsType<Border>(root.Children[0]);
            var stack = Assert.IsType<StackPanel>(border.Child);
            var bubbleGrid = Assert.IsType<Grid>(stack.Children[0]);
            var contentGrid = Assert.IsType<Grid>(bubbleGrid.Children[0]);
            var tb = Assert.IsType<MetroHub.Widgets.Catalog.MetroSync.Controls.MetroSyncSelectableTextBlock>(contentGrid.Children[1]);
            var timeBlock = Assert.IsType<TextBlock>(bubbleGrid.Children[1]);

            var lastTextInline = ((System.Windows.Documents.Paragraph)tb.Document.Blocks.FirstBlock).Inlines
                .LastOrDefault(i => i is not System.Windows.Documents.InlineUIContainer);
            var lastChar = (lastTextInline?.ContentEnd ?? tb.Document.ContentEnd).GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);
            var textEndPoint = tb.TranslatePoint(new Point(lastChar.Right, lastChar.Bottom), bubbleGrid);
            var textTopPoint = tb.TranslatePoint(new Point(lastChar.Right, lastChar.Top), bubbleGrid);
            var timeTopLeft = timeBlock.TranslatePoint(new Point(0, 0), bubbleGrid);

            bool wrappedBelow = timeTopLeft.Y >= textEndPoint.Y - 1.0;
            bool placedAfterText = timeTopLeft.X >= textEndPoint.X + 6.0;

            Assert.True(wrappedBelow || placedAfterText,
                $"Timestamp ({timeTopLeft.X:F1},{timeTopLeft.Y:F1}) overlapped URL end ({textEndPoint.X:F1}, top={textTopPoint.Y:F1}, bottom={textEndPoint.Y:F1}) for '{urlText}'");
        });
    }
}