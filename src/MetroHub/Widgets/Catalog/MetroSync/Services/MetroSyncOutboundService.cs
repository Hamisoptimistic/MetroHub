using System;
using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using MetroHub.Widgets.Catalog.MetroSync.Models;

namespace MetroHub.Widgets.Catalog.MetroSync.Services;

/// <summary>
/// Service responsible for PC -> Phone outbound message dispatch.
/// Handles sending text, clipboard images, and photo streams to Telegram,
/// normalizing responses into MetroSyncMessageItem (IsOutgoing = true),
/// caching local thumbnails, and atomically appending sent items to history.jsonl.
/// </summary>
public sealed class MetroSyncOutboundService
{
    public const long MaxPhotoSizeBytes = 10 * 1024 * 1024; // 10 MB
    public const long MaxDocumentSizeBytes = 50 * 1024 * 1024; // 50 MB
    public const int MaxTextLength = 4096;

    private static readonly Lazy<HttpClient> s_companionHttpClient = new(TelegramHttpTransport.CreateDedicatedClient);

    /// <summary>
    /// Sends browser-companion content (text, URL, or image URL) via paired MetroSync credentials.
    /// </summary>
    public static async Task<(bool Success, int StatusCode, string Message, MetroSyncMessageItem? SentItem)> SendFromCompanionAsync(
        string? text,
        string? url,
        string? imageUrl,
        Func<string, CancellationToken, Task<byte[]?>>? imageFetcher,
        CancellationToken ct = default)
    {
        if (!MetroSyncSecurity.Default.TryLoadCredentials(out var creds, out _) || creds == null)
        {
            return (false, 409, "MetroSync is not paired.", null);
        }

        try
        {
            var transport = new TelegramHttpTransport(
                s_companionHttpClient.Value,
                new Uri("https://api.telegram.org"),
                creds.BotToken);
            var outbound = new MetroSyncOutboundService(
                transport,
                new MetroSyncUpdateNormalizer(),
                MetroSyncHistoryStore.Default,
                MetroSyncThumbnails.Default);

            if (!string.IsNullOrWhiteSpace(imageUrl))
            {
                byte[]? imgBytes = imageFetcher != null
                    ? await imageFetcher(imageUrl, ct).ConfigureAwait(false)
                    : null;

                if (imgBytes is { Length: > 0 })
                {
                    try
                    {
                        using var ms = new MemoryStream(imgBytes, writable: false);
                        var photoItem = await outbound.SendPhotoAsync(creds.AllowedUserId, ms, caption: null, ct).ConfigureAwait(false);
                        return (true, 200, "Sent image to phone.", photoItem);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        TelegramHttpTransport.LogRedacted(ex, "MetroSyncOutboundService.CompanionSendPhotoFallback", creds.BotToken);
                    }
                }

                var fallbackItem = await outbound.SendTextAsync(creds.AllowedUserId, imageUrl, ct).ConfigureAwait(false);
                return (true, 200, "Sent image link to phone.", fallbackItem);
            }

            string payloadText = !string.IsNullOrWhiteSpace(text) ? text : (url ?? string.Empty);
            if (string.IsNullOrWhiteSpace(payloadText))
            {
                return (false, 400, "Nothing to send.", null);
            }

            if (payloadText.Length > MaxTextLength)
            {
                payloadText = payloadText[..MaxTextLength];
            }

            var sentItem = await outbound.SendTextAsync(creds.AllowedUserId, payloadText, ct).ConfigureAwait(false);
            return (true, 200, "Sent to phone.", sentItem);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncOutboundService.CompanionSend", creds.BotToken);
            return (false, 502, "Failed to send to Telegram.", null);
        }
    }

    private readonly ITelegramTransport _transport;
    private readonly MetroSyncUpdateNormalizer _normalizer;
    private readonly MetroSyncHistoryStore _historyStore;
    private readonly MetroSyncThumbnails _thumbnails;

    public MetroSyncOutboundService(
        ITelegramTransport transport,
        MetroSyncUpdateNormalizer normalizer,
        MetroSyncHistoryStore historyStore,
        MetroSyncThumbnails thumbnails)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(historyStore);
        ArgumentNullException.ThrowIfNull(thumbnails);

        _transport = transport;
        _normalizer = normalizer;
        _historyStore = historyStore;
        _thumbnails = thumbnails;
    }

    /// <summary>
    /// Sends a text message to Telegram, normalizes response into TextPayloadItem (IsOutgoing = true),
    /// and appends it to history.jsonl. If sending fails, history remains untouched.
    /// </summary>
    public async Task<TextPayloadItem> SendTextAsync(long chatId, string text, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chatId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        if (text.Length > MaxTextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(text), $"Text exceeds maximum length of {MaxTextLength} characters.");
        }

        using var doc = await _transport.SendMessageAsync(chatId, text, ct).ConfigureAwait(false);
        var item = _normalizer.NormalizeOutbound(doc.RootElement, DateTimeOffset.UtcNow);

        if (item is not TextPayloadItem textItem)
        {
            throw new InvalidOperationException("Failed to normalize outbound text message response.");
        }

        textItem.IsOutgoing = true;
        await _historyStore.AppendAsync(textItem, ct).ConfigureAwait(false);
        return textItem;
    }

    /// <summary>
    /// Sends an image stream to Telegram, normalizes response into ImagePayloadItem (IsOutgoing = true),
    /// generates a local 200px thumbnail, and appends it to history.jsonl.
    /// </summary>
    public Task<ImagePayloadItem> SendPhotoAsync(
        long chatId,
        Stream imageStream,
        string? caption = null,
        CancellationToken ct = default) =>
        SendPhotoAsync(chatId, imageStream, caption, progress: null, ct);

    public async Task<ImagePayloadItem> SendPhotoAsync(
        long chatId,
        Stream imageStream,
        string? caption,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chatId);
        ArgumentNullException.ThrowIfNull(imageStream);

        if (caption is not null && caption.Length > MaxTextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(caption), $"Caption exceeds maximum length of {MaxTextLength} characters.");
        }

        byte[] imageBytes;
        if (imageStream.CanSeek)
        {
            if (imageStream.Length > MaxPhotoSizeBytes)
            {
                throw new FileTooLargeException(MaxPhotoSizeBytes, "Image");
            }
            using var ms = new MemoryStream((int)imageStream.Length);
            await imageStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            imageBytes = ms.ToArray();
        }
        else
        {
            using var ms = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long totalRead = 0;
                while (true)
                {
                    int maxToRead = (int)Math.Min(buffer.Length, (MaxPhotoSizeBytes + 1) - totalRead);
                    int read = await imageStream.ReadAsync(buffer.AsMemory(0, maxToRead), ct).ConfigureAwait(false);
                    if (read == 0) break;

                    totalRead += read;
                    if (totalRead > MaxPhotoSizeBytes)
                    {
                        throw new FileTooLargeException(MaxPhotoSizeBytes, "Image");
                    }

                    await ms.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            imageBytes = ms.ToArray();
        }

        if (imageBytes.Length > MaxPhotoSizeBytes)
        {
            throw new FileTooLargeException(MaxPhotoSizeBytes, "Image");
        }

        using (var uploadStream = new MemoryStream(imageBytes, writable: false))
        {
            using var doc = progress is null
                ? await _transport.SendPhotoAsync(chatId, uploadStream, caption, ct).ConfigureAwait(false)
                : await _transport.SendPhotoAsync(chatId, uploadStream, caption, progress, ct).ConfigureAwait(false);
            var item = _normalizer.NormalizeOutbound(doc.RootElement, DateTimeOffset.UtcNow);

            if (item is not ImagePayloadItem photoItem)
            {
                throw new InvalidOperationException("Failed to normalize outbound photo message response.");
            }

            photoItem.IsOutgoing = true;

            // Generate and save local thumbnail (spec §7.4: do not re-download from Telegram)
            using (var thumbStream = new MemoryStream(imageBytes, writable: false))
            {
                var thumbPath = await _thumbnails.SaveThumbnailAsync(photoItem.MessageId, thumbStream, ct).ConfigureAwait(false);
                photoItem.ThumbnailFilePath = thumbPath;
            }

            await _historyStore.AppendAsync(photoItem, ct).ConfigureAwait(false);
            return photoItem;
        }
    }

    /// <summary>
    /// Sends a clipboard BitmapSource to Telegram, encoding to PNG/JPEG with a 10 MB limit
    /// on a background thread after capturing a thread-safe bitmap on the caller thread,
    /// generating a local 200px thumbnail, and appending it to history.jsonl.
    /// </summary>
    public Task<ImagePayloadItem> SendPhotoAsync(
        long chatId,
        BitmapSource bitmapSource,
        string? caption = null,
        CancellationToken ct = default) =>
        SendPhotoAsync(chatId, bitmapSource, caption, progress: null, ct);

    public async Task<ImagePayloadItem> SendPhotoAsync(
        long chatId,
        BitmapSource bitmapSource,
        string? caption,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chatId);
        ArgumentNullException.ThrowIfNull(bitmapSource);

        if (caption is not null && caption.Length > MaxTextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(caption), $"Caption exceeds maximum length of {MaxTextLength} characters.");
        }

        var safeSource = MetroSyncThumbnails.EnsureThreadSafeBitmap(bitmapSource);
        var imageBytes = await Task.Run(() => EncodeBitmap(safeSource), ct).ConfigureAwait(false);

        using (var uploadStream = new MemoryStream(imageBytes, writable: false))
        {
            using var doc = progress is null
                ? await _transport.SendPhotoAsync(chatId, uploadStream, caption, ct).ConfigureAwait(false)
                : await _transport.SendPhotoAsync(chatId, uploadStream, caption, progress, ct).ConfigureAwait(false);
            var item = _normalizer.NormalizeOutbound(doc.RootElement, DateTimeOffset.UtcNow);

            if (item is not ImagePayloadItem photoItem)
            {
                throw new InvalidOperationException("Failed to normalize outbound photo message response.");
            }

            photoItem.IsOutgoing = true;

            var thumbPath = await _thumbnails.SaveThumbnailAsync(photoItem.MessageId, safeSource, ct).ConfigureAwait(false);
            photoItem.ThumbnailFilePath = thumbPath;

            await _historyStore.AppendAsync(photoItem, ct).ConfigureAwait(false);
            return photoItem;
        }
    }

    /// <summary>
    /// Sends a file as a document to Telegram, normalizes response into FilePayloadItem (IsOutgoing = true),
    /// records the local file path so it is immediately marked as downloaded, and appends it to history.jsonl.
    /// </summary>
    public Task<FilePayloadItem> SendDocumentAsync(
        long chatId,
        string filePath,
        string? caption = null,
        CancellationToken ct = default) =>
        SendDocumentAsync(chatId, filePath, caption, progress: null, ct);

    public async Task<FilePayloadItem> SendDocumentAsync(
        long chatId,
        string filePath,
        string? caption,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chatId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File to upload was not found.", filePath);
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length == 0)
        {
            throw new ArgumentException("Cannot send empty (0-byte) file.", nameof(filePath));
        }

        if (fileInfo.Length > MaxDocumentSizeBytes)
        {
            throw new FileTooLargeException(MaxDocumentSizeBytes);
        }

        if (caption is not null && caption.Length > MaxTextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(caption), $"Caption exceeds maximum length of {MaxTextLength} characters.");
        }

        var fileName = Path.GetFileName(filePath);

        using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true))
        {
            using var doc = progress is null
                ? await _transport.SendDocumentAsync(chatId, fileStream, fileName, caption, ct).ConfigureAwait(false)
                : await _transport.SendDocumentAsync(chatId, fileStream, fileName, caption, progress, ct).ConfigureAwait(false);
            var item = _normalizer.NormalizeOutbound(doc.RootElement, DateTimeOffset.UtcNow);

            if (item is not FilePayloadItem fileItem)
            {
                throw new InvalidOperationException("Failed to normalize outbound document message response.");
            }

            fileItem.IsOutgoing = true;
            fileItem.LocalPath = filePath;
            if (string.IsNullOrWhiteSpace(fileItem.FileName) || fileItem.FileName == "document")
            {
                fileItem.FileName = fileName;
            }

            await _historyStore.AppendAsync(fileItem, ct).ConfigureAwait(false);
            return fileItem;
        }
    }

    /// <summary>
    /// Routes file upload: if file is an image (.png, .jpg, .jpeg) and &lt;= 10 MB,
    /// sends via SendPhotoAsync (generating local thumbnail); otherwise sends via SendDocumentAsync.
    /// </summary>
    public Task<MetroSyncMessageItem> SendFileAsync(
        long chatId,
        string filePath,
        string? caption = null,
        CancellationToken ct = default) =>
        SendFileAsync(chatId, filePath, caption, progress: null, ct);

    public async Task<MetroSyncMessageItem> SendFileAsync(
        long chatId,
        string filePath,
        string? caption,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chatId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File to upload was not found.", filePath);
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length == 0)
        {
            throw new ArgumentException("Cannot send empty (0-byte) file.", nameof(filePath));
        }

        if (fileInfo.Length > MaxDocumentSizeBytes)
        {
            throw new FileTooLargeException(MaxDocumentSizeBytes);
        }

        var ext = Path.GetExtension(filePath);
        bool isImageExt = ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

        if (isImageExt && fileInfo.Length <= MaxPhotoSizeBytes)
        {
            using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true);
            return await SendPhotoAsync(chatId, fileStream, caption, progress, ct).ConfigureAwait(false);
        }

        return await SendDocumentAsync(chatId, filePath, caption, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Encodes a BitmapSource into byte array. First tries PNG; if larger than 10 MB,
    /// falls back to JPEG (Quality 85). If still > 10 MB, throws FileTooLargeException.
    /// </summary>
    public static byte[] EncodeBitmap(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var safeSource = MetroSyncThumbnails.EnsureThreadSafeBitmap(bitmap);

        // Try PNG first
        using (var pngMs = new MemoryStream())
        {
            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(safeSource));
            pngEncoder.Save(pngMs);
            if (pngMs.Length <= MaxPhotoSizeBytes)
            {
                return pngMs.ToArray();
            }
        }

        // Exceeds 10 MB: try JPEG (quality 85)
        using (var jpegMs = new MemoryStream())
        {
            var jpegEncoder = new JpegBitmapEncoder { QualityLevel = 85 };
            jpegEncoder.Frames.Add(BitmapFrame.Create(safeSource));
            jpegEncoder.Save(jpegMs);
            if (jpegMs.Length <= MaxPhotoSizeBytes)
            {
                return jpegMs.ToArray();
            }
        }

        throw new FileTooLargeException(MaxPhotoSizeBytes, "Image");
    }
}
