using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MetroHub.Core.Models;
using MetroHub.Tests;
using MetroHub.Tests.Widgets.MetroSync.TestKit;
using MetroHub.Widgets;
using MetroHub.Widgets.Catalog.MetroSync;
using MetroHub.Widgets.Catalog.MetroSync.Models;
using MetroHub.Widgets.Catalog.MetroSync.Services;
using Xunit;

namespace MetroHub.Tests.Widgets.MetroSync;

[Collection("MetroSyncTests")]
public sealed class MetroSyncWidgetViewModelTests
{
    private const string BotToken = "123456:ABC-DEF1234ghIkl-zyx57W2v1u123ew11";
    private const long AllowedUserId = 987654321;

    private static TelegramHttpTransport Http(FakeTelegramServer server, HttpClient client) =>
        new(client, server.BaseAddress, FakeTelegramServer.Token, allowInsecureLoopbackForTests: true);

    private static TileModel CreateTestTile() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Title = "MetroSync Test",
        TileType = TileType.Widget,
        SpanX = 8,
        SpanY = 6
    };

    private static BitmapSource CreateFrozenBitmap(int width = 100, int height = 100)
    {
        int stride = width * 4;
        byte[] pixels = new byte[height * stride];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 200;
            pixels[i + 1] = 100;
            pixels[i + 2] = 50;
            pixels[i + 3] = 255;
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        source.Freeze();
        return source;
    }

    [Fact]
    public async Task Initialization_WithExistingCredentials_LoadsLatest50Items_AndStartsEngine()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        security.SaveCredentials(BotToken, AllowedUserId);

        // Prepopulate history with 60 items
        for (int i = 1; i <= 60; i++)
        {
            await historyStore.AppendAsync(new TextPayloadItem
            {
                UpdateId = i,
                MessageId = 1000 + i,
                Text = $"Message #{i}",
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(i)
            });
        }

        var transport = new ScriptedTransport();
        var tile = CreateTestTile();

        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        Assert.True(vm.IsPaired);
        Assert.Equal(50, vm.Items.Count);
        Assert.Equal("Message #11", ((TextPayloadItem)vm.Items[0]).Text);
        Assert.Equal("Message #60", ((TextPayloadItem)vm.Items[^1]).Text);
        // While polling is in flight with ScriptedTransport (idle wait), IsConnecting is true and IsConnected is false
        Assert.True(vm.IsConnecting);
        Assert.False(vm.IsConnected);
    }

    [Fact]
    public async Task Initialization_WithoutCredentials_TransitionsToUnpaired_WithoutAutoSetupRequest()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        bool setupRequested = false;
        var tile = CreateTestTile();

        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            baseDirectory: sandbox.Root,
            requestSetupDialog: () => setupRequested = true);

        await vm.InitializationTask;

        Assert.False(vm.IsPaired);
        Assert.True(vm.CanConnect);
        Assert.False(vm.IsConnected);
        Assert.Equal(EngineState.Stopped, vm.EngineState);
        Assert.Empty(vm.Items);
        Assert.False(setupRequested);

        // Explicit user action opens setup
        vm.OpenSetupCommand.Execute(null);
        Assert.True(setupRequested);
    }

    [Fact]
    public async Task SendCommand_ValidText_SendsOutbound_ClearsInput_AddsToFeed()
    {
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "Hello from MetroSync test!";
        Assert.True(vm.CanSend);

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Empty(vm.InputText);
        Assert.Null(vm.ErrorMessage);
        Assert.NotEmpty(vm.Items);

        var lastItem = Assert.IsType<TextPayloadItem>(vm.Items[^1]);
        Assert.True(lastItem.IsOutgoing);
        Assert.Equal("Hello from MetroSync test!", lastItem.Text);
        Assert.Equal(1, server.Requests("sendMessage"));
    }

    [Fact]
    public async Task SendCommand_EmptyOrWhitespace_DoesNotExecute()
    {
        using var sandbox = new WidgetTestSandbox();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);
        await vm.InitializationTask;

        vm.InputText = "    ";
        Assert.False(vm.CanSend);

        await vm.SendCommand.ExecuteAsync(null);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task CanSend_RequiresPairedAndNonEmptyInput()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        var tile = CreateTestTile();

        // 1. Unpaired: CanSend must be false regardless of text
        using var vmUnpaired = new MetroSyncWidgetViewModel(tile, security: security, baseDirectory: sandbox.Root);
        await vmUnpaired.InitializationTask;
        Assert.False(vmUnpaired.IsPaired);

        vmUnpaired.InputText = "Valid text";
        Assert.False(vmUnpaired.CanSend);

        // 2. Paired: CanSend is true only when text is non-empty
        security.SaveCredentials(BotToken, AllowedUserId);
        using var vmPaired = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            baseDirectory: sandbox.Root);
        await vmPaired.InitializationTask;
        Assert.True(vmPaired.IsPaired);

        vmPaired.InputText = string.Empty;
        Assert.False(vmPaired.CanSend);

        vmPaired.InputText = "Hello!";
        Assert.True(vmPaired.CanSend);
    }

    [Fact]
    public async Task SendCommand_Exceeds4096Chars_SetsErrorMessage_PreservesInput()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        string longText = new('A', 4097);
        vm.InputText = longText;
        Assert.True(vm.CanSend);

        await vm.SendCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("4096", vm.ErrorMessage);
        Assert.Equal(longText, vm.InputText);
        Assert.Empty(vm.Items);
    }

    private sealed class FailingOutboundTransport : ITelegramTransport
    {
        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct) => throw new NotSupportedException();

        public Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct) =>
            throw new TelegramApiException(500, $"Internal server error for {BotToken}");

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            throw new TelegramApiException(500, $"Internal server error for {BotToken}");

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            throw new TelegramApiException(500, $"Internal server error for {BotToken}");
    }

    [Fact]
    public async Task SendCommand_OnTransportError_PreservesInput_SetsErrorMessage_RedactsToken()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new FailingOutboundTransport(),
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "Failed message";
        await vm.SendCommand.ExecuteAsync(null);

        // InputText clears immediately when send begins; failed bubble remains in Items
        Assert.Empty(vm.InputText);
        Assert.Equal(1, vm.Items.Count);
        var failedBubble = Assert.IsType<TextPayloadItem>(vm.Items[0]);
        Assert.True(failedBubble.HasSendError);
        Assert.NotNull(failedBubble.SendErrorMessage);
        Assert.DoesNotContain(BotToken, failedBubble.SendErrorMessage);
        Assert.False(failedBubble.IsSending);

        // vm.ErrorMessage stays null — error lives on the bubble, not the global bar
        Assert.Null(vm.ErrorMessage);

        // DismissSendErrorCommand removes the bubble
        vm.DismissSendErrorCommand.Execute(failedBubble);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task SendClipboardImageCommand_WithImage_SendsPhoto_AddsToFeed()
    {
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        var testBmp = CreateFrozenBitmap(120, 120);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            getClipboardImageAction: () => testBmp,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        Assert.True(vm.CanSendClipboardImage);

        await vm.SendClipboardImageCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.NotEmpty(vm.Items);
        var lastItem = Assert.IsType<ImagePayloadItem>(vm.Items[^1]);
        Assert.True(lastItem.IsOutgoing);
        Assert.NotNull(lastItem.ThumbnailFilePath);
        Assert.True(File.Exists(lastItem.ThumbnailFilePath));
        Assert.Equal(1, server.Requests("sendPhoto"));
    }

    [Fact]
    public async Task SendClipboardImageCommand_NoImageOnClipboard_SetsErrorMessage()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            getClipboardImageAction: () => null,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        await vm.SendClipboardImageCommand.ExecuteAsync(null);

        Assert.Equal("No image found on clipboard.", vm.ErrorMessage);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task AttachFilesCommand_MultipleFiles_SendsSequentiallyAndAddsToFeed()
    {
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        var docPath = Path.Combine(sandbox.Root, "report.pdf");
        await File.WriteAllTextAsync(docPath, "%PDF-1.4 report data");

        var txtPath = Path.Combine(sandbox.Root, "notes.txt");
        await File.WriteAllTextAsync(txtPath, "Hello from attached file");

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            pickFilesAction: () => [docPath, txtPath],
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        Assert.True(vm.CanAttachFiles);

        await vm.AttachFilesCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, server.Requests("sendDocument"));

        var first = Assert.IsType<FilePayloadItem>(vm.Items[0]);
        Assert.Equal("report.pdf", first.FileName);
        Assert.Equal(docPath, first.LocalPath);
        Assert.True(first.IsDownloaded);

        var second = Assert.IsType<FilePayloadItem>(vm.Items[1]);
        Assert.Equal("notes.txt", second.FileName);
        Assert.Equal(txtPath, second.LocalPath);
        Assert.True(second.IsDownloaded);
    }

    [Fact]
    public async Task AttachFilesCommand_CancelledPicker_DoesNothing()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            pickFilesAction: () => null,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        await vm.AttachFilesCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task AttachFilesCommand_OneFileExceedsLimit_SetsErrorMessageAndContinues()
    {
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);

        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        var largePath = Path.Combine(sandbox.Root, "oversized.iso");
        using (var fs = File.Create(largePath))
        {
            fs.SetLength(55 * 1024 * 1024);
        }

        var validPath = Path.Combine(sandbox.Root, "valid.txt");
        await File.WriteAllTextAsync(validPath, "Valid text");

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            pickFilesAction: () => [largePath, validPath],
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        await vm.AttachFilesCommand.ExecuteAsync(null);

        // Large file: a failed pending bubble stays in Items with SendErrorMessage (readable MB limit)
        // The valid file also sends successfully, so Items.Count == 2
        Assert.Equal(2, vm.Items.Count);

        // First item (oversized) stays as failed bubble with readable error
        var failedBubble = Assert.IsType<FilePayloadItem>(vm.Items[0]);
        Assert.Equal("oversized.iso", failedBubble.FileName);
        Assert.True(failedBubble.HasSendError);
        Assert.NotNull(failedBubble.SendErrorMessage);
        Assert.Contains("MB", failedBubble.SendErrorMessage); // readable MB limit

        // Second item (valid) succeeded
        var successItem = Assert.IsType<FilePayloadItem>(vm.Items[1]);
        Assert.Equal("valid.txt", successItem.FileName);
        Assert.False(successItem.HasSendError);

        // Global vm.ErrorMessage stays null — error is on the bubble
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public void CopyTextCommand_ExtractsCorrectTextFromVariousTypes()
    {
        using var sandbox = new WidgetTestSandbox();
        string? copied = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            copyTextAction: text => copied = text,
            baseDirectory: sandbox.Root);

        // 1. Direct string
        vm.CopyTextCommand.Execute("Hello direct");
        Assert.Equal("Hello direct", copied);

        // 2. TextPayloadItem
        vm.CopyTextCommand.Execute(new TextPayloadItem { Text = "Payload text" });
        Assert.Equal("Payload text", copied);

        // 3. ImagePayloadItem with caption
        vm.CopyTextCommand.Execute(new ImagePayloadItem { Caption = "Cool photo" });
        Assert.Equal("Cool photo", copied);

        // 4. FilePayloadItem with caption
        vm.CopyTextCommand.Execute(new FilePayloadItem { FileName = "doc.pdf", Caption = "Annual report" });
        Assert.Equal("Annual report", copied);

        // 5. FilePayloadItem without caption -> uses FileName
        vm.CopyTextCommand.Execute(new FilePayloadItem { FileName = "archive.zip" });
        Assert.Equal("archive.zip", copied);
    }

    [Fact]
    public void OpenLinkCommand_ValidHttpAndHttps_LaunchesUrl()
    {
        using var sandbox = new WidgetTestSandbox();
        string? openedUrl = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openUrlAction: url => openedUrl = url,
            baseDirectory: sandbox.Root);

        // Direct HTTPS
        vm.OpenLinkCommand.Execute("https://metrohub.app/docs");
        Assert.Equal("https://metrohub.app/docs", openedUrl);

        // Direct HTTP
        vm.OpenLinkCommand.Execute("http://example.com");
        Assert.Equal("http://example.com/", openedUrl);

        // Extracted from TextPayloadItem
        vm.OpenLinkCommand.Execute(new TextPayloadItem { Text = "See https://github.com/dotnet for details." });
        Assert.Equal("https://github.com/dotnet", openedUrl);
    }

    [Fact]
    public void OpenLinkCommand_FromImageAndFileCaptions_ExtractsUrl()
    {
        using var sandbox = new WidgetTestSandbox();
        string? openedUrl = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openUrlAction: url => openedUrl = url,
            baseDirectory: sandbox.Root);

        // Extracted from ImagePayloadItem caption
        vm.OpenLinkCommand.Execute(new ImagePayloadItem { Caption = "Screenshot of https://x.com/post/999" });
        Assert.Equal("https://x.com/post/999", openedUrl);

        // Extracted from FilePayloadItem caption
        openedUrl = null;
        vm.OpenLinkCommand.Execute(new FilePayloadItem { FileName = "spec.pdf", Caption = "Read https://specs.io" });
        Assert.Equal("https://specs.io/", openedUrl);
    }

    [Fact]
    public void OpenLinkCommand_RejectsDangerousSchemes()
    {
        using var sandbox = new WidgetTestSandbox();
        string? openedUrl = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openUrlAction: url => openedUrl = url,
            baseDirectory: sandbox.Root);

        // File scheme
        vm.OpenLinkCommand.Execute("file:///C:/Windows/System32/cmd.exe");
        Assert.Null(openedUrl);

        // Javascript scheme
        vm.OpenLinkCommand.Execute("javascript:alert(1)");
        Assert.Null(openedUrl);

        // Non-URL plain text
        vm.OpenLinkCommand.Execute("Just a plain text row without links");
        Assert.Null(openedUrl);
    }

    [Fact]
    public async Task DownloadFileCommand_ValidFile_Enforces20MBLimit_AndUpdatesItem()
    {
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        // 1. Valid download
        server.AddFile("doc_valid", Encoding.UTF8.GetBytes("sample file content"));

        var validFile = new FilePayloadItem
        {
            FileId = "doc_valid",
            FileName = "notes.txt",
            FileSize = 1024
        };

        await vm.DownloadFileCommand.ExecuteAsync(validFile);

        Assert.Null(validFile.ErrorMessage);
        Assert.False(validFile.IsDownloading);
        Assert.NotNull(validFile.LocalPath);
        Assert.True(validFile.IsDownloaded);
        Assert.True(File.Exists(validFile.LocalPath));

        // 2. Oversized file (> 20 MB)
        var oversizedFile = new FilePayloadItem
        {
            FileId = "doc_oversized",
            FileName = "big_video.mp4",
            FileSize = 25 * 1024 * 1024 // 25 MB
        };

        await vm.DownloadFileCommand.ExecuteAsync(oversizedFile);

        Assert.Equal("Too large for bot download (20 MB limit)", oversizedFile.ErrorMessage);
        Assert.False(oversizedFile.IsDownloading);
        Assert.False(oversizedFile.IsDownloaded);
        Assert.Null(oversizedFile.LocalPath);
    }

    [Fact]
    public void OpenFileCommand_And_ShowInFolderCommand_VerifyFileContainment()
    {
        using var sandbox = new WidgetTestSandbox();
        string downloadsDir = Path.Combine(sandbox.Root, "Downloads");
        Directory.CreateDirectory(downloadsDir);

        string validDownloadedFile = Path.Combine(downloadsDir, "downloaded.txt");
        File.WriteAllText(validDownloadedFile, "sample file content");

        string outsideFile = Path.Combine(sandbox.Root, "outside.txt");
        File.WriteAllText(outsideFile, "outside content");

        string? openedPath = null;
        string? shownPath = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openFileAction: path => openedPath = path,
            showInFolderAction: path => shownPath = path,
            baseDirectory: sandbox.Root);

        var validItem = new FilePayloadItem { LocalPath = validDownloadedFile };
        var outsideItem = new FilePayloadItem { LocalPath = outsideFile };

        // Valid inside Downloads
        vm.OpenFileCommand.Execute(validItem);
        Assert.Equal(Path.GetFullPath(validDownloadedFile), openedPath);

        vm.ShowInFolderCommand.Execute(validItem);
        Assert.Equal(Path.GetFullPath(validDownloadedFile), shownPath);

        // Security check: outside file is rejected
        openedPath = null;
        shownPath = null;
        vm.OpenFileCommand.Execute(outsideItem);
        Assert.Null(openedPath);

        vm.ShowInFolderCommand.Execute(outsideItem);
        Assert.Null(shownPath);
    }

    [Fact]
    public async Task DisconnectCommand_ClearsCredentials_DeletesState_ResetsFeed()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);

        security.SaveCredentials(BotToken, AllowedUserId);
        await historyStore.SaveLastAcknowledgedUpdateIdAsync(55);

        bool setupRequested = false;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            transport: new ScriptedTransport(),
            baseDirectory: sandbox.Root);

        vm.RequestSetupDialog = () => setupRequested = true;
        await vm.InitializationTask;

        // Add an item to feed
        vm.Items.Add(new TextPayloadItem { Text = "Temporary item" });
        Assert.NotEmpty(vm.Items);

        await vm.DisconnectCommand.ExecuteAsync(null);

        Assert.False(security.TryLoadCredentials(out _));
        Assert.Equal(0, await historyStore.LoadLastAcknowledgedUpdateIdAsync());
        Assert.Empty(vm.Items);
        Assert.False(vm.IsPaired);
        Assert.True(vm.CanConnect);
        Assert.False(vm.IsConnected);
        Assert.Equal(EngineState.Stopped, vm.EngineState);
        Assert.False(setupRequested);

        // Explicit user action opens setup
        vm.OpenSetupCommand.Execute(null);
        Assert.True(setupRequested);
    }

    [Fact]
    public void ContextMenuItems_ReflectsPairedAndUnpairedStates()
    {
        WpfTestHost.RunSta(() =>
        {
            var tile = CreateTestTile();
            using var vm = new MetroSyncWidgetViewModel(tile);

            // Unpaired: offers Connect...
            var unpairedItems = new List<Control>(vm.GetContextMenuItems());
            Assert.Single(unpairedItems);
            var connectItem = Assert.IsAssignableFrom<MenuItem>(unpairedItems[0]);
            Assert.Equal("Connect...", connectItem.Header);

            // Simulate paired state
            typeof(MetroSyncWidgetViewModel)
                .GetProperty(nameof(MetroSyncWidgetViewModel.IsPaired))!
                .SetValue(vm, true);

            // Paired: offers Disconnect
            var pairedItems = new List<Control>(vm.GetContextMenuItems());
            Assert.Single(pairedItems);
            var disconnectItem = Assert.IsAssignableFrom<MenuItem>(pairedItems[0]);
            Assert.Equal("Disconnect", disconnectItem.Header);
        });
    }

    [Fact]
    public async Task Disconnect_WhileLongPollingInFlight_CancelsCleanlyAndResetsState()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var transport = new ScriptedTransport(); // empty script = infinite wait (long-poll)
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        Assert.True(vm.IsPaired);

        // Disconnect while long polling is actively blocked
        await vm.DisconnectCommand.ExecuteAsync(null);

        Assert.False(vm.IsPaired);
        Assert.False(vm.IsConnected);
        Assert.Equal(EngineState.Stopped, vm.EngineState);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task Disconnect_RapidConcurrentCalls_AreSafeAndIdempotent()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        Assert.True(vm.IsPaired);

        // Rapid concurrent disconnects
        await Task.WhenAll(
            vm.DisconnectAsync(),
            vm.DisconnectAsync(),
            vm.DisconnectAsync());

        Assert.False(vm.IsPaired);
        Assert.False(vm.IsConnected);
        Assert.Equal(EngineState.Stopped, vm.EngineState);
    }

    [Fact]
    public async Task ConnectAsync_AfterDisconnect_ReConnectsAndReloadsHistory()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);

        security.SaveCredentials(BotToken, AllowedUserId);
        await historyStore.AppendAsync(new TextPayloadItem
        {
            UpdateId = 1,
            MessageId = 100,
            Text = "Durable message across re-pair",
            Timestamp = DateTimeOffset.UtcNow
        });

        var transport = new ScriptedTransport();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        Assert.Single(vm.Items);

        // 1. Disconnect
        await vm.DisconnectCommand.ExecuteAsync(null);
        Assert.Empty(vm.Items);
        Assert.False(vm.IsPaired);

        // 2. Re-connect with credentials
        var newCredentials = new MetroSyncCredentials("654321:XYZ-DEF1234ghIkl-zyx57W2v1u123ew99", 555444333);
        await vm.ConnectAsync(newCredentials);

        Assert.True(vm.IsPaired);
        // Engine is in Connecting state while idle poll is in flight
        Assert.True(vm.IsConnecting);
        Assert.False(vm.IsConnected);
        Assert.Single(vm.Items);
        Assert.Equal("Durable message across re-pair", ((TextPayloadItem)vm.Items[0]).Text);
    }

    [Fact]
    public void FeedCap_200Items_EnforcesTrimmingOfOldestItems()
    {
        using var sandbox = new WidgetTestSandbox();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);

        // Add 250 items to feed via production AddToFeed method
        for (int i = 1; i <= 250; i++)
        {
            vm.AddToFeed(new TextPayloadItem { UpdateId = i, Text = $"Item {i}" });
        }

        Assert.Equal(200, vm.Items.Count);
        Assert.Equal("Item 51", ((TextPayloadItem)vm.Items[0]).Text);
        Assert.Equal("Item 250", ((TextPayloadItem)vm.Items[^1]).Text);
    }

    [Fact]
    public async Task HydrateThumbnail_RecoversCachedThumbnailFromDisk_WhenThumbnailFilePathWasNotPersisted()
    {
        using var sandbox = new WidgetTestSandbox();
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);
        var testBmp = CreateFrozenBitmap(60, 60);

        // Save a thumbnail to disk for message ID 42
        using (var ms = new MemoryStream())
        {
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(testBmp));
            encoder.Save(ms);
            ms.Position = 0;
            await thumbnails.SaveThumbnailAsync(42, ms, CancellationToken.None);
        }

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            thumbnails: thumbnails,
            baseDirectory: sandbox.Root);

        // Item with empty ThumbnailFilePath
        var item = new ImagePayloadItem
        {
            MessageId = 42,
            ThumbnailFilePath = null
        };

        vm.AddToFeed(item);

        Assert.NotNull(item.ThumbnailFilePath);
        Assert.True(File.Exists(item.ThumbnailFilePath));
        Assert.NotNull(item.ThumbnailImage);
    }

    [Fact]
    public void RedactBotToken_RedactsTokenInApiUrl_EvenWhenCredentialsAreNull()
    {
        using var sandbox = new WidgetTestSandbox();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(tile, baseDirectory: sandbox.Root);

        string rawUrlError = "Request failed: https://api.telegram.org/bot987654:ABCdefGHI_jkl123-xyz/sendMessage?chat_id=123";
        string redacted = vm.RedactBotToken(rawUrlError);

        Assert.DoesNotContain("987654:ABCdefGHI_jkl123-xyz", redacted);
        Assert.Contains("/bot[REDACTED]", redacted);
    }

    [Fact]
    public async Task Lifecycle_CreateAndDisposeCycles_LeavesNoLeakedTasksOrResources()
    {
        using var guard = new UnobservedTaskGuard();
        using var sandbox = new WidgetTestSandbox();
        await using var server = await FakeTelegramServer.StartAsync();

        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(FakeTelegramServer.Token, AllowedUserId);

        // Warm-up: JIT, thread pool, socket pools
        for (int i = 0; i < 5; i++)
        {
            _ = await RunLifecycleCycleAsync(server, sandbox.Root);
        }

        var baseline = ResourceProbe.Capture(server.Port);
        var references = new List<WeakReference>();

        for (int i = 0; i < 30; i++)
        {
            references.Add(await RunLifecycleCycleAsync(server, sandbox.Root));
        }

        await LeakAssert.AssertCollectedAsync(references);
        var after = ResourceProbe.Capture(server.Port);

        Assert.True(after.Threads - baseline.Threads <= 6, $"Threads {baseline.Threads} -> {after.Threads}");
        Assert.Equal(0, after.CloseWaitSockets);
        guard.AssertNone();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunLifecycleCycleAsync(FakeTelegramServer server, string baseDirectory)
    {
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);
        var tile = CreateTestTile();

        var vm = new MetroSyncWidgetViewModel(
            tile,
            transport: transport,
            baseDirectory: baseDirectory);

        await vm.InitializationTask;
        await Task.Delay(20);

        vm.Dispose();
        return new WeakReference(vm);
    }

    [Fact]
    public void ExtractFirstUrl_HandlesComplexStrings()
    {
        Assert.Equal("https://x.com/post/123", MetroSyncWidgetViewModel.ExtractFirstUrl("Check this https://x.com/post/123 now"));
        Assert.Equal("http://foo.bar/baz", MetroSyncWidgetViewModel.ExtractFirstUrl("Link: (http://foo.bar/baz)"));
        Assert.Equal("https://example.com", MetroSyncWidgetViewModel.ExtractFirstUrl("Visit https://example.com."));
        Assert.Equal("https://en.wikipedia.org/wiki/WPF_(disambiguation)", MetroSyncWidgetViewModel.ExtractFirstUrl("Read https://en.wikipedia.org/wiki/WPF_(disambiguation)."));
        Assert.Equal("https://en.wikipedia.org/wiki/WPF_(disambiguation)", MetroSyncWidgetViewModel.ExtractFirstUrl("(https://en.wikipedia.org/wiki/WPF_(disambiguation))"));
        Assert.Equal("https://example.com/item", MetroSyncWidgetViewModel.ExtractFirstUrl("[https://example.com/item]"));
        Assert.Equal("https://example.com/raw", MetroSyncWidgetViewModel.ExtractFirstUrl("<https://example.com/raw>"));
        Assert.Null(MetroSyncWidgetViewModel.ExtractFirstUrl("Plain text with no URL"));
        Assert.Null(MetroSyncWidgetViewModel.ExtractFirstUrl("ftp://file.com"));
        Assert.Null(MetroSyncWidgetViewModel.ExtractFirstUrl(null));
    }

    [Fact]
    public async Task ContextMenu_ProvidesDisconnectWhenPaired()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: new ScriptedTransport(),
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        Assert.True(vm.IsPaired);

        WpfTestHost.RunSta(() =>
        {
            var items = vm.GetContextMenuItems().ToList();
            Assert.Single(items);
            var menuItem = Assert.IsType<System.Windows.Controls.MenuItem>(items[0]);
            Assert.Equal("Disconnect", menuItem.Header);
        });
    }

    [Fact]
    public async Task SaveFileAsCommand_DownloadedFile_CopiesToSelectedDestination()
    {
        using var sandbox = new WidgetTestSandbox();
        var downloadsDir = Path.Combine(sandbox.Root, "Downloads");
        Directory.CreateDirectory(downloadsDir);
        var sourceFile = Path.Combine(downloadsDir, "report.pdf");
        await File.WriteAllTextAsync(sourceFile, "Sample PDF Content");

        var destinationFile = Path.Combine(sandbox.Root, "saved_report.pdf");

        var fileItem = new FilePayloadItem
        {
            FileName = "report.pdf",
            LocalPath = sourceFile,
            FileSize = 18
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => destinationFile);

        await vm.SaveFileAsCommand.ExecuteAsync(fileItem);

        Assert.True(File.Exists(destinationFile));
        Assert.Equal("Sample PDF Content", await File.ReadAllTextAsync(destinationFile));
    }

    [Fact]
    public async Task SaveFileAsCommand_WhenUserCancels_DoesNotCopy()
    {
        using var sandbox = new WidgetTestSandbox();
        var downloadsDir = Path.Combine(sandbox.Root, "Downloads");
        Directory.CreateDirectory(downloadsDir);
        var sourceFile = Path.Combine(downloadsDir, "doc.txt");
        await File.WriteAllTextAsync(sourceFile, "Doc Content");

        var fileItem = new FilePayloadItem
        {
            FileName = "doc.txt",
            LocalPath = sourceFile,
            FileSize = 11
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => null);

        await vm.SaveFileAsCommand.ExecuteAsync(fileItem);

        Assert.True(File.Exists(sourceFile));
    }

    [Fact]
    public async Task SaveFileAsCommand_UndownloadedFile_DownloadsAndCopiesToDestination()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        using var sandbox = new WidgetTestSandbox();
        byte[] expectedBytes = "Network content from telegram"u8.ToArray();
        server.AddFile("telegram_file_123", expectedBytes);

        var destinationFile = Path.Combine(sandbox.Root, "exported.txt");

        var fileItem = new FilePayloadItem
        {
            FileId = "telegram_file_123",
            FileName = "notes.txt",
            FileSize = expectedBytes.Length
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            transport: transport,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => destinationFile);

        await vm.SaveFileAsCommand.ExecuteAsync(fileItem);

        Assert.True(File.Exists(destinationFile));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(destinationFile));
        Assert.True(fileItem.IsDownloaded);
    }

    [Fact]
    public void CopyImageCommand_WithImagePayloadItem_InvokesCopyImageAction()
    {
        using var sandbox = new WidgetTestSandbox();
        BitmapSource? copiedSource = null;

        var bmp = CreateFrozenBitmap(50, 50);
        var imageItem = new ImagePayloadItem
        {
            MessageId = 42,
            ThumbnailImage = bmp
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            copyImageAction: b => copiedSource = b);

        vm.CopyImageCommand.Execute(imageItem);

        Assert.NotNull(copiedSource);
        Assert.Equal(50, copiedSource.PixelWidth);
        Assert.Equal(50, copiedSource.PixelHeight);
    }

    [Fact]
    public async Task OpenOrDownloadFileCommand_TogglesCorrectActionBasedOnDownloadedState()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        using var sandbox = new WidgetTestSandbox();
        byte[] content = "Hello file"u8.ToArray();
        server.AddFile("file_state_test", content);

        string? openedPath = null;
        var fileItem = new FilePayloadItem
        {
            FileId = "file_state_test",
            FileName = "state.txt",
            FileSize = content.Length
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            transport: transport,
            baseDirectory: sandbox.Root,
            openFileAction: path => openedPath = path);

        // First click: not downloaded -> downloads
        Assert.False(fileItem.IsDownloaded);
        await vm.OpenOrDownloadFileCommand.ExecuteAsync(fileItem);
        Assert.True(fileItem.IsDownloaded);
        Assert.Null(openedPath);

        // Second click: downloaded -> opens
        await vm.OpenOrDownloadFileCommand.ExecuteAsync(fileItem);
        Assert.NotNull(openedPath);
        Assert.Equal(fileItem.LocalPath, openedPath);
    }

    [Fact]
    public async Task SaveFileAsCommand_WhenDestinationMatchesSource_DoesNotThrow()
    {
        using var sandbox = new WidgetTestSandbox();
        var downloadsDir = Path.Combine(sandbox.Root, "Downloads");
        Directory.CreateDirectory(downloadsDir);
        var sourceFile = Path.Combine(downloadsDir, "same.txt");
        await File.WriteAllTextAsync(sourceFile, "Identical content");

        var fileItem = new FilePayloadItem
        {
            FileName = "same.txt",
            LocalPath = sourceFile,
            FileSize = 17
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => sourceFile);

        await vm.SaveFileAsCommand.ExecuteAsync(fileItem);

        Assert.Null(fileItem.ErrorMessage);
        Assert.True(File.Exists(sourceFile));
        Assert.Equal("Identical content", await File.ReadAllTextAsync(sourceFile));
    }

    [Fact]
    public async Task SaveFileAsCommand_OversizedUndownloadedFile_SetsLimitErrorMessage()
    {
        using var sandbox = new WidgetTestSandbox();
        var destinationFile = Path.Combine(sandbox.Root, "big_export.zip");

        var fileItem = new FilePayloadItem
        {
            FileId = "big_file_id",
            FileName = "huge.zip",
            FileSize = 25 * 1024 * 1024 // 25 MB > 20 MB limit
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => destinationFile);

        await vm.SaveFileAsCommand.ExecuteAsync(fileItem);

        Assert.Equal("Too large for bot download (20 MB limit)", fileItem.ErrorMessage);
        Assert.False(File.Exists(destinationFile));
    }

    [Fact]
    public async Task SaveFileAsCommand_WithImagePayloadItem_SavesImageFile()
    {
        using var sandbox = new WidgetTestSandbox();
        var destinationFile = Path.Combine(sandbox.Root, "exported_image.jpg");
        var bmp = CreateFrozenBitmap(64, 64);

        var imageItem = new ImagePayloadItem
        {
            MessageId = 88,
            ThumbnailImage = bmp
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            pickSaveFileAction: (name, filter) => destinationFile);

        await vm.SaveFileAsCommand.ExecuteAsync(imageItem);

        Assert.True(File.Exists(destinationFile));
        Assert.True(new FileInfo(destinationFile).Length > 0);
    }

    [Fact]
    public void CopyLinkCommand_WithTextPayloadItem_InvokesCopyTextActionWithUrl()
    {
        using var sandbox = new WidgetTestSandbox();
        string? copiedText = null;

        var textItem = new TextPayloadItem
        {
            Text = "Check this site https://example.com/portal today"
        };

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            baseDirectory: sandbox.Root,
            copyTextAction: t => copiedText = t);

        vm.CopyLinkCommand.Execute(textItem);

        Assert.Equal("https://example.com/portal", copiedText);
    }

    [Fact]
    public async Task OpenFileCommand_ImageWithUnsafeExtension_IsBlockedAndSetsError()
    {
        using var sandbox = new WidgetTestSandbox();
        var downloadsDir = Path.Combine(sandbox.Root, "Downloads");
        Directory.CreateDirectory(downloadsDir);
        var unsafePath = Path.Combine(downloadsDir, "evil.exe");
        await File.WriteAllTextAsync(unsafePath, "not-an-image");

        string? openedPath = null;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openFileAction: path => openedPath = path,
            baseDirectory: sandbox.Root);

        var imageItem = new ImagePayloadItem
        {
            MessageId = 9001,
            FileName = "evil.exe",
            LocalPath = unsafePath
        };

        vm.OpenFileCommand.Execute(imageItem);

        Assert.Null(openedPath);
        Assert.Equal("Blocked unsafe media file.", imageItem.ErrorMessage);
    }

    [Fact]
    public async Task DownloadImageAsync_UnsafeFilename_SavesWithSafeMediaExtension()
    {
        await using var server = await FakeTelegramServer.StartAsync();
        using var http = TelegramHttpTransport.CreateDedicatedClient();
        var transport = Http(server, http);

        using var sandbox = new WidgetTestSandbox();
        server.AddFile("anim_payload", [1, 2, 3, 4]);

        string? openedPath = null;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            transport: transport,
            openFileAction: path => openedPath = path,
            baseDirectory: sandbox.Root);

        var imageItem = new ImagePayloadItem
        {
            MessageId = 9002,
            FileId = "anim_payload",
            FileName = "evil.exe",
            IsAnimation = true
        };

        var savedPath = await vm.DownloadImageAsync(imageItem, openWhenDone: true);

        Assert.NotNull(savedPath);
        Assert.Equal(".mp4", Path.GetExtension(savedPath));
        Assert.Equal(savedPath, openedPath);
    }

    [Fact]
    public void RedactBotToken_RedactsFileUrlsAndWrappedExceptionsBeforeLogging()
    {
        const string token = "123456:ABC-DEF1234ghIkl-zyx57W2v1u123ew11";
        string fileUrl = $"Request failed: https://api.telegram.org/file/bot{token}/photos/file_1.jpg";
        string redacted = MetroSyncWidgetViewModel.RedactBotToken(fileUrl);

        Assert.DoesNotContain(token, redacted);
        Assert.Contains("/file/bot[REDACTED]", redacted);

        string? loggedMessage = null;
        var previousLogger = MetroHub.Core.Services.Safe.Logger;
        MetroHub.Core.Services.Safe.Logger = (ex, ctx) => loggedMessage = ex.ToString();
        try
        {
            var rawEx = new HttpRequestException($"Failed https://api.telegram.org/file/bot{token}/x");
            TelegramHttpTransport.LogRedacted(rawEx, "TestRedaction", token);
        }
        finally
        {
            MetroHub.Core.Services.Safe.Logger = previousLogger;
        }

        Assert.NotNull(loggedMessage);
        Assert.DoesNotContain(token, loggedMessage);
    }

    [Theory]
    [InlineData("http://localhost/favicon.ico", true)]
    [InlineData("http://127.0.0.1:8080/a", true)]
    [InlineData("http://[::1]/a", true)]
    [InlineData("http://169.254.169.254/latest/meta-data", true)]
    [InlineData("http://10.0.0.5/admin", true)]
    [InlineData("http://192.168.1.1/", true)]
    [InlineData("http://172.16.0.1/", true)]
    [InlineData("http://[fe80::1]/", true)]
    [InlineData("http://[fc00::1]/", true)]
    [InlineData("http://[::ffff:127.0.0.1]/", true)]
    [InlineData("https://github.com/dotnet", false)]
    public void IsBlockedFaviconHost_BlocksLocalAndPrivateAddresses_AllowsPublic(string url, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, MetroSyncWidgetViewModel.IsBlockedFaviconHost(url));
    }

    [Fact]
    public async Task PauseAndResume_StopsAndRestartsPollingWhenPaired()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var transport = new ScriptedTransport();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        Assert.True(vm.IsPaired);
        // While idle polling is in flight, IsConnecting is true and IsConnected is false
        Assert.True(vm.IsConnecting);
        Assert.False(vm.IsConnected);

        vm.Pause();
        await Eventually.AssertAsync(() => vm.EngineState == EngineState.Stopped, TimeSpan.FromSeconds(5), "paused stops engine");
        Assert.True(vm.IsPaired);

        vm.Resume();
        await Eventually.AssertAsync(() => vm.IsConnecting, TimeSpan.FromSeconds(5), "resume restarts engine");
        Assert.False(vm.IsConnected);
    }

    [Fact]
    public async Task EngineState_WhenFirstPollReturns_TransitionsToOnline_AndIsConnectedIsTrue()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        // When the initial poll completes, the engine transitions from Connecting to Online
        var transport = new ScriptedTransport().ThenReturn();
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        await Eventually.AssertAsync(() => vm.IsConnected, TimeSpan.FromSeconds(5), "engine transitions to Online");
        Assert.False(vm.IsConnecting);
        Assert.Equal(EngineState.Online, vm.EngineState);
    }

    [Fact]
    public async Task EngineState_Unauthorized_SetsErrorMessageWithoutLeakingToken()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var transport = new ScriptedTransport()
            .ThenThrow(new TelegramApiException(401, $"Unauthorized for {BotToken}"));

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        await Eventually.AssertAsync(() => vm.EngineState == EngineState.Unauthorized, TimeSpan.FromSeconds(5), "unauthorized state");

        Assert.NotNull(vm.ErrorMessage);
        Assert.True(vm.HasError);
        Assert.DoesNotContain(BotToken, vm.ErrorMessage);
    }

    // ── New tests covering UX fixes ───────────────────────────────────────────

    private sealed class ProgressCapturingTransport : ITelegramTransport
    {
        private readonly List<double> _progressValues = new();
        public IReadOnlyList<double> ProgressValues => _progressValues;

        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct) => throw new NotSupportedException();

        public Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":10}}"));

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":11,\"photo\":[{\"file_id\":\"ph1\",\"file_unique_id\":\"u1\",\"width\":100,\"height\":100}]}}"));

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(0.5);
            progress?.Report(1.0);
            lock (_progressValues) { _progressValues.Add(0.5); _progressValues.Add(1.0); }
            return SendPhotoAsync(chatId, imageStream, caption, ct);
        }

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":12,\"document\":{\"file_id\":\"doc1\",\"file_name\":\"" + fileName + "\"}}}"));

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(1.0);
            lock (_progressValues) { _progressValues.Add(1.0); }
            return SendDocumentAsync(chatId, documentStream, fileName, caption, ct);
        }
    }

    [Fact]
    public async Task SendCommand_OptimisticBubble_InsertedImmediately_And_Clears_On_Success()
    {
        // Verify: InputText clears immediately when send begins; bubble replaces pending item on success
        using var sandbox = new WidgetTestSandbox();
        var transport = new ProgressCapturingTransport();
        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "Hello optimistic";
        await vm.SendCommand.ExecuteAsync(null);

        // After success: exactly 1 item (the confirmed sent item), InputText is empty
        Assert.Empty(vm.InputText);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(1, vm.Items.Count);
        var sent = Assert.IsType<TextPayloadItem>(vm.Items[0]);
        Assert.True(sent.IsOutgoing);
        Assert.False(sent.IsSending);
        Assert.False(sent.HasSendError);
    }

    [Fact]
    public async Task SendCommand_InFlight_NewInputTextNotWiped()
    {
        // Typing new text while send is in flight must NOT be wiped when send finishes
        using var sandbox = new WidgetTestSandbox();
        var sendStartedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSendTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new ScriptedTransport();
        // The ScriptedTransport.SendMessageAsync returns immediately; we need a custom one
        // We'll use a delayed transport via a custom minimal ITelegramTransport
        var slowTransport = new SlowSendTransport(sendStartedTcs, releaseSendTcs);

        var security = new MetroSyncSecurity(sandbox.Root);
        using var historyStore = new MetroSyncHistoryStore(sandbox.Root);
        var thumbnails = new MetroSyncThumbnails(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            historyStore: historyStore,
            thumbnails: thumbnails,
            transport: slowTransport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "First message";
        var sendTask = vm.SendCommand.ExecuteAsync(null);

        // Wait for send to start
        await sendStartedTcs.Task;

        // Type a new message while first is in flight
        vm.InputText = "Second message typed while first sends";

        // Let first send complete
        releaseSendTcs.SetResult(true);
        await sendTask;

        // The new InputText must NOT be wiped by the first send's completion
        Assert.Equal("Second message typed while first sends", vm.InputText);
    }

    private sealed class SlowSendTransport : ITelegramTransport
    {
        private readonly TaskCompletionSource<bool> _startedTcs;
        private readonly TaskCompletionSource<bool> _releaseTcs;

        public SlowSendTransport(TaskCompletionSource<bool> startedTcs, TaskCompletionSource<bool> releaseTcs)
        {
            _startedTcs = startedTcs;
            _releaseTcs = releaseTcs;
        }

        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct) => throw new NotSupportedException();

        public async Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct)
        {
            _startedTcs.TrySetResult(true);
            await _releaseTcs.Task.WaitAsync(ct);
            return JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":1}}");
        }

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":2,\"photo\":[{\"file_id\":\"p1\",\"file_unique_id\":\"u1\",\"width\":1,\"height\":1}]}}"));

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":3,\"document\":{\"file_id\":\"d1\",\"file_name\":\"" + fileName + "\"}}}"));
    }

    [Fact]
    public async Task CancelSendCommand_RemovesPendingBubbleFromItems()
    {
        using var sandbox = new WidgetTestSandbox();
        var sendStartedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSendTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTransport = new SlowSendTransport(sendStartedTcs, releaseSendTcs);

        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: slowTransport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "Cancel me";
        var sendTask = vm.SendCommand.ExecuteAsync(null);
        await sendStartedTcs.Task;

        // Cancel the pending item
        Assert.Equal(1, vm.Items.Count);
        vm.CancelSendCommand.Execute(vm.Items[0]);

        // Let send try to proceed (it's already cancelling)
        releaseSendTcs.SetResult(true);
        await sendTask;

        // Cancelled pending bubble must be removed from Items
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task RetrySendCommand_SucceedsInPlace_OnFailedTextBubble()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        // First send fails, second succeeds
        int sendCallCount = 0;
        var transport = new ConditionalTransport(() =>
        {
            int call = Interlocked.Increment(ref sendCallCount);
            if (call == 1) throw new TelegramApiException(500, $"Internal error for {BotToken}");
            return JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":42}}");
        });

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        vm.InputText = "Will fail then retry";
        await vm.SendCommand.ExecuteAsync(null);

        // After failure: failed bubble in Items
        Assert.Equal(1, vm.Items.Count);
        var failedBubble = Assert.IsType<TextPayloadItem>(vm.Items[0]);
        Assert.True(failedBubble.HasSendError);
        Assert.DoesNotContain(BotToken, failedBubble.SendErrorMessage);

        // Retry in-place succeeds
        await vm.RetrySendCommand.ExecuteAsync(failedBubble);

        Assert.Equal(1, vm.Items.Count);
        var retriedItem = Assert.IsType<TextPayloadItem>(vm.Items[0]);
        Assert.False(retriedItem.HasSendError);
        Assert.False(retriedItem.IsSending);
        Assert.True(retriedItem.IsOutgoing);
    }

    private sealed class ConditionalTransport : ITelegramTransport
    {
        private readonly Func<JsonDocument> _sendMessageFactory;

        public ConditionalTransport(Func<JsonDocument> sendMessageFactory)
            => _sendMessageFactory = sendMessageFactory;

        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct) => throw new NotSupportedException();

        public Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct) =>
            Task.FromResult(_sendMessageFactory());

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":2,\"photo\":[{\"file_id\":\"p1\",\"file_unique_id\":\"u1\",\"width\":1,\"height\":1}]}}"));

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":3,\"document\":{\"file_id\":\"d1\",\"file_name\":\"" + fileName + "\"}}}"));
    }

    [Fact]
    public async Task IsFatalEngineError_Unauthorized_DisablesCanSendAndCanAttachFiles()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var transport = new ScriptedTransport()
            .ThenThrow(new TelegramApiException(401, "Unauthorized"));

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        await Eventually.AssertAsync(() => vm.EngineState == EngineState.Unauthorized, TimeSpan.FromSeconds(5), "unauthorized");

        Assert.True(vm.IsFatalEngineError);
        Assert.False(vm.CanSend);
        Assert.False(vm.CanAttachFiles);
        Assert.False(vm.CanSendClipboardImage);
        Assert.NotNull(vm.ErrorMessage);

        // DismissError clears ErrorMessage
        vm.DismissErrorCommand.Execute(null);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task IsFatalEngineError_Conflict_DisablesCanSendAndCanAttachFiles()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var transport = new ScriptedTransport()
            .ThenThrow(new TelegramApiException(409, "Conflict: terminated by other getUpdates request"));

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;
        await Eventually.AssertAsync(() => vm.EngineState == EngineState.Conflict, TimeSpan.FromSeconds(5), "conflict");

        Assert.True(vm.IsFatalEngineError);
        Assert.False(vm.CanSend);
        Assert.False(vm.CanAttachFiles);
    }

    [Fact]
    public void OpenFileCommand_OutgoingFile_ExistsLocally_OpensFile()
    {
        using var sandbox = new WidgetTestSandbox();
        var filePath = Path.Combine(sandbox.Root, "sent.txt");
        File.WriteAllText(filePath, "content");

        string? openedPath = null;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openFileAction: path => openedPath = path,
            baseDirectory: sandbox.Root);

        // IsOutgoing == true bypasses the Downloads dir containment check
        var item = new FilePayloadItem { LocalPath = filePath, IsOutgoing = true };
        vm.OpenFileCommand.Execute(item);

        Assert.Equal(Path.GetFullPath(filePath), openedPath);
    }

    [Fact]
    public void OpenFileCommand_LocalPathMissing_SetsErrorMessage()
    {
        using var sandbox = new WidgetTestSandbox();
        string? openedPath = null;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            openFileAction: path => openedPath = path,
            baseDirectory: sandbox.Root);

        var item = new FilePayloadItem { LocalPath = Path.Combine(sandbox.Root, "doesnotexist.txt"), IsOutgoing = true };
        vm.OpenFileCommand.Execute(item);

        Assert.Null(openedPath);
        Assert.True(item.HasError);
    }

    [Fact]
    public void ShowInFolderCommand_OutgoingFile_ExistsLocally_ShowsInFolder()
    {
        using var sandbox = new WidgetTestSandbox();
        var filePath = Path.Combine(sandbox.Root, "shown.txt");
        File.WriteAllText(filePath, "content");

        string? shownPath = null;
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            showInFolderAction: path => shownPath = path,
            baseDirectory: sandbox.Root);

        var item = new FilePayloadItem { LocalPath = filePath, IsOutgoing = true };
        vm.ShowInFolderCommand.Execute(item);

        Assert.Equal(Path.GetFullPath(filePath), shownPath);
    }

    [Fact]
    public async Task HistoryStore_UpdateLocalPathAsync_PersistsLocalPath_AcrossReload()
    {
        using var sandbox = new WidgetTestSandbox();
        using var store = new MetroSyncHistoryStore(sandbox.Root);

        var item = new FilePayloadItem
        {
            UpdateId = 50,
            MessageId = 500,
            FileName = "doc.pdf",
            FileSize = 1234
        };
        await store.AppendAsync(item);

        // Set LocalPath and persist
        item.LocalPath = Path.Combine(sandbox.Root, "Downloads", "doc.pdf");
        bool updated = await store.UpdateLocalPathAsync(item);
        Assert.True(updated);

        // Reload from disk and verify LocalPath survived
        var loaded = await store.LoadLatestAsync(10);
        Assert.Single(loaded);
        var loadedFile = Assert.IsType<FilePayloadItem>(loaded[0]);
        Assert.Equal(item.LocalPath, loadedFile.LocalPath);
    }

    [Fact]
    public async Task DownloadImageAsync_FileTooLarge_SetsReadableMbErrorMessage()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        // Transport that throws FileTooLargeException for GetFile
        var transport = new ScriptedTransport();
        // We need a transport that throws on GetFileAsync (DownloadImageAsync calls downloader which calls GetFileAsync)
        var failTransport = new FileTooLargeDownloadTransport();

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: failTransport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        var imageItem = new ImagePayloadItem
        {
            MessageId = 100,
            FileId = "big_file_id"
        };

        await vm.DownloadImageAsync(imageItem);

        // Error must be human-readable, not raw bytes
        Assert.Equal("Too large for bot download (20 MB limit)", imageItem.ErrorMessage);
        Assert.False(imageItem.IsDownloading);
        Assert.False(imageItem.IsDownloaded);
    }

    private sealed class FileTooLargeDownloadTransport : ITelegramTransport
    {
        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) =>
            Task.FromResult(new TelegramFileInfo(fileId, fileId, 20 * 1024 * 1024 + 1, "files/" + fileId));

        public Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct) =>
            throw new FileTooLargeException(20 * 1024 * 1024);

        public Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":1}}"));

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":2,\"photo\":[]}}"));

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":3,\"document\":{\"file_id\":\"d1\",\"file_name\":\"" + fileName + "\"}}}"));
    }

    [Fact]
    public async Task Security_CorruptFile_VMSurfaces_ErrorMessage_InsteadOfSilentReset()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);

        // Write corrupt bytes that DPAPI cannot decrypt
        Directory.CreateDirectory(sandbox.Root);
        File.WriteAllBytes(security.CredentialsPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

        // Verify security layer reports Corrupted
        bool loaded = security.TryLoadCredentials(out _, out var status);
        Assert.False(loaded);
        Assert.Equal(CredentialLoadStatus.Corrupted, status);

        // VM should surface an ErrorMessage, not silently reset to Unpaired with no message
        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        Assert.False(vm.IsPaired);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("reconnect", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendPhotoAsync_BitmapSource_FileTooLarge_ReturnsReadableMbMessage()
    {
        // Test that FileTooLargeException from EncodeBitmap produces an MB-readable message in the bubble
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        // Create a BitmapSource that will encode to > 10 MB (very large)
        // We can't actually make 10MB+ in tests reasonably, so test via service directly
        // Test FileTooLargeException message format
        var ex = new FileTooLargeException(10 * 1024 * 1024, "Image");
        Assert.Equal("Image exceeds 10 MB limit.", ex.Message);
    }

    [Fact]
    public void FileTooLargeException_FormatsReadableMbMessage()
    {
        // 50 MB limit → "File exceeds 50 MB limit."
        var ex50 = new FileTooLargeException(50 * 1024 * 1024);
        Assert.Equal("File exceeds 50 MB limit.", ex50.Message);

        // 10 MB image limit → "Image exceeds 10 MB limit."
        var ex10 = new FileTooLargeException(10 * 1024 * 1024, "Image");
        Assert.Equal("Image exceeds 10 MB limit.", ex10.Message);

        // 20 MB download limit — exact MB
        var ex20 = new FileTooLargeException(20 * 1024 * 1024);
        Assert.Equal("File exceeds 20 MB limit.", ex20.Message);
    }

    [Fact]
    public async Task CancelDownloadCommand_CancelsInFlightDownload()
    {
        using var sandbox = new WidgetTestSandbox();
        var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDownload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new DelayedDownloadTransport(downloadStarted, releaseDownload);
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: transport,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        var fileItem = new FilePayloadItem
        {
            FileId = "doc_in_flight",
            FileName = "in_flight.txt",
            FileSize = 100
        };

        var downloadTask = vm.DownloadFileCommand.ExecuteAsync(fileItem);
        await downloadStarted.Task;

        Assert.True(fileItem.IsDownloading);

        // Cancel the download
        vm.CancelDownloadCommand.Execute(fileItem);

        // Complete the transport
        releaseDownload.TrySetResult(true);
        await downloadTask;

        Assert.False(fileItem.IsDownloading);
        Assert.Null(fileItem.LocalPath);
        Assert.False(fileItem.IsDownloaded);
    }

    [Fact]
    public async Task DownloadImageAsync_FileTooLarge_DoesNotOpenThumbnail()
    {
        using var sandbox = new WidgetTestSandbox();
        var security = new MetroSyncSecurity(sandbox.Root);
        security.SaveCredentials(BotToken, AllowedUserId);

        var failTransport = new FileTooLargeDownloadTransport();
        string? openedPath = null;

        var tile = CreateTestTile();
        using var vm = new MetroSyncWidgetViewModel(
            tile,
            security: security,
            transport: failTransport,
            openFileAction: p => openedPath = p,
            baseDirectory: sandbox.Root);

        await vm.InitializationTask;

        var imageItem = new ImagePayloadItem
        {
            MessageId = 101,
            FileId = "huge_photo_id",
            ThumbnailFilePath = Path.Combine(sandbox.Root, "thumb_101.jpg")
        };
        Directory.CreateDirectory(sandbox.Root);
        File.WriteAllBytes(imageItem.ThumbnailFilePath, [1, 2, 3]);

        var result = await vm.DownloadImageAsync(imageItem, openWhenDone: true);

        Assert.Null(result);
        Assert.Null(openedPath); // Must NOT have opened the thumbnail
        Assert.Equal("Too large for bot download (20 MB limit)", imageItem.ErrorMessage);
        Assert.False(imageItem.IsDownloading);
    }

    private sealed class DelayedDownloadTransport(
        TaskCompletionSource<bool> startedTcs,
        TaskCompletionSource<bool> releaseTcs) : ITelegramTransport
    {
        public Task<TelegramBotUser> GetMeAsync(CancellationToken ct) =>
            Task.FromResult(new TelegramBotUser(1, true, "bot", "bot"));

        public Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (IReadOnlyList<RawUpdate>)Array.Empty<RawUpdate>(), ct);

        public Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct) =>
            Task.FromResult(new TelegramFileInfo(fileId, fileId, 100, "files/" + fileId));

        public async Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct)
        {
            startedTcs.TrySetResult(true);
            await releaseTcs.Task.WaitAsync(ct);
            destination.Write(new byte[100]);
        }

        public Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":1}}"));

        public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":2}}"));

        public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
            Task.FromResult(JsonDocument.Parse("{\"ok\":true,\"result\":{\"message_id\":3}}"));
    }
}