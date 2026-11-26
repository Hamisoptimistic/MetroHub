using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using MetroHub.Core.Services;

namespace MetroHub.Widgets.Catalog.MetroSync.Services;

/// <summary>
/// Minimal Telegram Bot API transport. The bot token appears in every URL, so this class
/// never logs a URL and never puts one into an exception message.
/// The HttpClient must have an infinite Timeout; per-call deadlines come from CancellationTokens.
/// </summary>
public sealed partial class TelegramHttpTransport : ITelegramTransport
{
    [GeneratedRegex(@"/bot[0-9]+:[A-Za-z0-9_-]+", RegexOptions.IgnoreCase)]
    private static partial Regex BotUrlTokenRegex();

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly string _token;
    private readonly string _apiRoot;
    private readonly string _fileRoot;

    public TelegramHttpTransport(HttpClient http, Uri apiBase, string token, bool allowInsecureLoopbackForTests = false)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(apiBase);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        // HTTPS only. Plain HTTP is accepted solely for loopback AND when tests explicitly opt in.
        if (apiBase.Scheme != Uri.UriSchemeHttps && !(allowInsecureLoopbackForTests && apiBase.IsLoopback))
            throw new ArgumentException("Telegram traffic must use HTTPS.", nameof(apiBase));

        _http = http;
        _token = token.Trim();
        var root = apiBase.GetLeftPart(UriPartial.Authority);
        _apiRoot = $"{root}/bot{_token}/";
        _fileRoot = $"{root}/file/bot{_token}/";
    }

    internal static string RedactBotToken(string text, string? botToken = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!string.IsNullOrWhiteSpace(botToken))
        {
            text = text.Replace(botToken.Trim(), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        }
        return BotUrlTokenRegex().Replace(text, "/bot[REDACTED]");
    }

    internal static bool ContainsPotentialToken(string? text, string? botToken = null)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!string.IsNullOrWhiteSpace(botToken) &&
            text.Contains(botToken.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return BotUrlTokenRegex().IsMatch(text);
    }

    internal static Exception SanitizeException(Exception ex, string? botToken = null)
    {
        if (!ContainsPotentialToken(ex.ToString(), botToken))
        {
            return ex;
        }

        return new InvalidOperationException($"[{ex.GetType().Name}] {RedactBotToken(ex.Message, botToken)}");
    }

    internal static void LogRedacted(Exception ex, string context, string? botToken = null) =>
        Safe.Log(SanitizeException(ex, botToken), context);

    internal static void LogThrottledRedacted(Exception ex, string throttleKey, string? botToken = null) =>
        Safe.LogThrottled(SanitizeException(ex, botToken), throttleKey);

    private static Exception? SanitizeInnerException(Exception? inner, string? botToken)
    {
        if (inner == null) return null;
        return ContainsPotentialToken(inner.ToString(), botToken)
            ? new InvalidOperationException($"[{inner.GetType().Name}] {RedactBotToken(inner.Message, botToken)}")
            : inner;
    }

    /// <summary>The only sanctioned place to construct an HttpClient for Telegram traffic.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "SocketsHttpHandler ownership transferred to HttpClient with disposeHandler: true.")]
    public static HttpClient CreateDedicatedClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
        };

        try
        {
            return new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan, // long-poll + uploads; deadlines come from CTS
            };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    public async Task<TelegramBotUser> GetMeAsync(CancellationToken ct)
    {
        var url = $"{_apiRoot}getMe";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        try
        {
            var result = doc.RootElement.GetProperty("result");
            var id = result.GetProperty("id").GetInt64();
            var isBot = result.TryGetProperty("is_bot", out var ib) && ib.GetBoolean();
            var firstName = result.TryGetProperty("first_name", out var fn) && fn.ValueKind == JsonValueKind.String
                ? fn.GetString() ?? string.Empty
                : string.Empty;
            var username = result.TryGetProperty("username", out var un) && un.ValueKind == JsonValueKind.String
                ? un.GetString()
                : null;

            return new TelegramBotUser(id, isBot, firstName, username);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new JsonException("Unexpected getMe response shape.", e);
        }
    }

    public async Task<IReadOnlyList<RawUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct)
    {
        var url = $"{_apiRoot}getUpdates?timeout={timeoutSeconds}&limit=100&allowed_updates=%5B%22message%22%5D";
        if (offset != 0) url += $"&offset={offset}";

        var pollTimeout = TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 0) + 15);
        using var doc = await GetJsonAsync(url, pollTimeout, ct).ConfigureAwait(false);
        try
        {
            var result = doc.RootElement.GetProperty("result");
            var list = new List<RawUpdate>(result.GetArrayLength());
            foreach (var element in result.EnumerateArray())
                list.Add(new RawUpdate(element.GetProperty("update_id").GetInt64(), element.Clone()));
            return list;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new JsonException("Unexpected getUpdates response shape.", e); // transient for the engine
        }
    }

    public async Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        var url = $"{_apiRoot}getFile?file_id={Uri.EscapeDataString(fileId)}";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        try
        {
            var r = doc.RootElement.GetProperty("result");
            return new TelegramFileInfo(
                r.GetProperty("file_id").GetString()!,
                r.GetProperty("file_unique_id").GetString()!,
                r.TryGetProperty("file_size", out var size) && size.TryGetInt64(out var s) ? s : null,
                r.TryGetProperty("file_path", out var path) ? path.GetString() : null);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new JsonException("Unexpected getFile response shape.", e);
        }
    }

    public async Task DownloadAsync(string filePath, Stream destination, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (!destination.CanWrite) throw new ArgumentException("Destination stream must be writable.", nameof(destination));

        // file_path comes from Telegram, but never trust it blindly.
        if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains("..", StringComparison.Ordinal) || filePath.Contains('\\'))
            throw new ArgumentException("Invalid file path.", nameof(filePath));

        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transferCts.CancelAfter(TransferTimeout);

        HttpResponseMessage response;
        try
        {
            response = await _http
                .GetAsync(_fileRoot + filePath.TrimStart('/'), HttpCompletionOption.ResponseHeadersRead, transferCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && transferCts.IsCancellationRequested)
        {
            throw new TimeoutException("File download timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            // Redact URI to guarantee token never leaks in logs or messages
            throw new HttpRequestException("HTTP download request failed.", SanitizeInnerException(ex.InnerException, _token), ex.StatusCode);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new TelegramApiException((int)response.StatusCode, "Download failed");

            // Declared size is a hint only; the streamed count below is the real guard.
            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
                throw new FileTooLargeException(maxBytes);

            await using var source = await response.Content.ReadAsStreamAsync(transferCts.Token).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(transferCts.Token);
            try
            {
                long total = 0;
                while (true)
                {
                    stallCts.CancelAfter(ReadStallTimeout);
                    int read = await source.ReadAsync(buffer.AsMemory(), stallCts.Token).ConfigureAwait(false);
                    if (read == 0) break;

                    total += read;
                    if (total > maxBytes) throw new FileTooLargeException(maxBytes);
                    await destination.WriteAsync(buffer.AsMemory(0, read), transferCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && (stallCts.IsCancellationRequested || transferCts.IsCancellationRequested))
            {
                throw new TimeoutException("File download timed out.", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    public async Task<JsonDocument> SendMessageAsync(long chatId, string text, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(chatId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, 4096, nameof(text));

        var url = $"{_apiRoot}sendMessage";
        var payload = new { chat_id = chatId, text };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var content = new ByteArrayContent(jsonBytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        return await PostJsonAsync(url, content, ct).ConfigureAwait(false);
    }

    public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, CancellationToken ct) =>
        SendPhotoAsync(chatId, imageStream, caption, progress: null, ct);

    public Task<JsonDocument> SendPhotoAsync(long chatId, Stream imageStream, string? caption, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(chatId);
        ArgumentNullException.ThrowIfNull(imageStream);

        const long maxPhotoSizeBytes = 10 * 1024 * 1024; // 10 MB
        string contentType = "image/jpeg";
        string fileName = "photo.jpg";

        if (imageStream.CanSeek)
        {
            if (imageStream.Length > maxPhotoSizeBytes)
            {
                throw new FileTooLargeException(maxPhotoSizeBytes, "Image");
            }

            if (imageStream.Position != 0)
            {
                imageStream.Position = 0;
            }

            if (imageStream.Length >= 8)
            {
                var header = new byte[8];
                int read = imageStream.Read(header, 0, 8);
                imageStream.Position = 0;
                if (read == 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
                {
                    contentType = "image/png";
                    fileName = "photo.png";
                }
            }
        }

        return SendMultipartMediaAsync(
            "sendPhoto",
            "photo",
            "Image",
            chatId,
            imageStream,
            fileName,
            contentType,
            maxPhotoSizeBytes,
            caption,
            progress,
            ct);
    }

    public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, CancellationToken ct) =>
        SendDocumentAsync(chatId, documentStream, fileName, caption, progress: null, ct);

    public Task<JsonDocument> SendDocumentAsync(long chatId, Stream documentStream, string fileName, string? caption, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(chatId);
        ArgumentNullException.ThrowIfNull(documentStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        const long maxDocSizeBytes = 50 * 1024 * 1024; // 50 MB
        if (documentStream.CanSeek)
        {
            if (documentStream.Length > maxDocSizeBytes)
            {
                throw new FileTooLargeException(maxDocSizeBytes);
            }

            if (documentStream.Position != 0)
            {
                documentStream.Position = 0;
            }
        }

        return SendMultipartMediaAsync(
            "sendDocument",
            "document",
            "File",
            chatId,
            documentStream,
            fileName,
            "application/octet-stream",
            maxDocSizeBytes,
            caption,
            progress,
            ct);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of child HttpContent objects is transferred to MultipartFormDataContent which disposes them.")]
    private async Task<JsonDocument> SendMultipartMediaAsync(
        string method,
        string fieldName,
        string mediaKind,
        long chatId,
        Stream stream,
        string fileName,
        string contentType,
        long maxBytes,
        string? caption,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (caption is not null && caption.Length > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(caption), "Caption exceeds 4,096 characters.");
        }

        var url = $"{_apiRoot}{method}";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "chat_id");

        if (!string.IsNullOrEmpty(caption))
        {
            form.Add(new StringContent(caption), "caption");
        }

        var mediaContent = new ProgressStreamContent(stream, maxBytes, mediaKind, progress);
        mediaContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        form.Add(mediaContent, fieldName, fileName);

        return await PostJsonAsync(url, form, TransferTimeout, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetUserProfilePhotoBytesAsync(long userId, CancellationToken ct)
    {
        try
        {
            var url = $"{_apiRoot}getUserProfilePhotos?user_id={userId}&limit=1";
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("photos", out var photos) ||
                photos.ValueKind != JsonValueKind.Array ||
                photos.GetArrayLength() == 0)
            {
                return null;
            }

            var firstPhotoSizes = photos[0];
            if (firstPhotoSizes.ValueKind != JsonValueKind.Array ||
                firstPhotoSizes.GetArrayLength() == 0)
            {
                return null;
            }

            var firstSize = firstPhotoSizes[0];
            if (!firstSize.TryGetProperty("file_id", out var fileIdProp) ||
                fileIdProp.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var fileId = fileIdProp.GetString();
            if (string.IsNullOrWhiteSpace(fileId))
            {
                return null;
            }

            var fileInfo = await GetFileAsync(fileId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(fileInfo.FilePath) ||
                fileInfo.FilePath.Contains("..", StringComparison.Ordinal) ||
                fileInfo.FilePath.Contains('\\'))
            {
                return null;
            }

            using var ms = new MemoryStream();
            await DownloadAsync(fileInfo.FilePath, ms, maxBytes: 2 * 1024 * 1024, ct).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "TelegramHttpTransport.GetUserProfilePhotoBytes", _token);
            return null;
        }
    }

    public async Task<byte[]?> GetBotPhotoBytesAsync(string? username, long botId, CancellationToken ct)
    {
        try
        {
            string? fileId = null;

            // 1. Try getChat with @username if available, or botId
            string target = !string.IsNullOrWhiteSpace(username)
                ? $"@{username.TrimStart('@')}"
                : (botId > 0 ? botId.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);

            if (!string.IsNullOrEmpty(target))
            {
                var url = $"{_apiRoot}getChat?chat_id={Uri.EscapeDataString(target)}";
                using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("photo", out var photo))
                {
                    if (photo.TryGetProperty("small_file_id", out var smallProp) &&
                        smallProp.ValueKind == JsonValueKind.String)
                    {
                        fileId = smallProp.GetString();
                    }
                    else if (photo.TryGetProperty("big_file_id", out var bigProp) &&
                             bigProp.ValueKind == JsonValueKind.String)
                    {
                        fileId = bigProp.GetString();
                    }
                }
            }

            // 2. Fallback to getUserProfilePhotos if getChat returned no photo
            if (string.IsNullOrWhiteSpace(fileId) && botId > 0)
            {
                var photosUrl = $"{_apiRoot}getUserProfilePhotos?user_id={botId}&limit=1";
                using var photosDoc = await GetJsonAsync(photosUrl, ct).ConfigureAwait(false);
                if (photosDoc.RootElement.TryGetProperty("result", out var pResult) &&
                    pResult.TryGetProperty("photos", out var photos) &&
                    photos.ValueKind == JsonValueKind.Array &&
                    photos.GetArrayLength() > 0)
                {
                    var firstSizes = photos[0];
                    if (firstSizes.ValueKind == JsonValueKind.Array && firstSizes.GetArrayLength() > 0)
                    {
                        var firstSize = firstSizes[0];
                        if (firstSize.TryGetProperty("file_id", out var fProp) && fProp.ValueKind == JsonValueKind.String)
                        {
                            fileId = fProp.GetString();
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(fileId))
            {
                return null;
            }

            var fileInfo = await GetFileAsync(fileId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(fileInfo.FilePath) ||
                fileInfo.FilePath.Contains("..", StringComparison.Ordinal) ||
                fileInfo.FilePath.Contains('\\'))
            {
                return null;
            }

            using var ms = new MemoryStream();
            await DownloadAsync(fileInfo.FilePath, ms, maxBytes: 2 * 1024 * 1024, ct).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogRedacted(ex, "TelegramHttpTransport.GetBotPhotoBytes", _token);
            return null;
        }
    }

    private Task<JsonDocument> PostJsonAsync(string url, HttpContent content, CancellationToken ct) =>
        PostJsonAsync(url, content, DefaultRequestTimeout, ct);

    private async Task<JsonDocument> PostJsonAsync(string url, HttpContent content, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            response = await _http
                .PostAsync(url, content, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("Telegram API request timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            // Redact URI to guarantee token never leaks in logs or messages
            throw new HttpRequestException("HTTP request to Telegram API failed.", SanitizeInnerException(ex.InnerException, _token), ex.StatusCode);
        }

        return await ParseApiResponseAsync(response, timeoutCts, ct).ConfigureAwait(false);
    }

    private Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) =>
        GetJsonAsync(url, DefaultRequestTimeout, ct);

    private async Task<JsonDocument> GetJsonAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("Telegram API request timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            // Redact URI to guarantee token never leaks in logs or messages
            throw new HttpRequestException("HTTP request to Telegram API failed.", SanitizeInnerException(ex.InnerException, _token), ex.StatusCode);
        }

        return await ParseApiResponseAsync(response, timeoutCts, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ParseApiResponseAsync(HttpResponseMessage response, CancellationTokenSource timeoutCts, CancellationToken ct)
    {
        using (response)
        {
            JsonDocument doc;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException("Telegram API response timed out.", ex);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
                // e.g. an HTML 502 from a proxy. Keep the status, drop the body.
                throw new TelegramApiException((int)response.StatusCode, "Non-JSON error response");
            }

            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return doc;

            var code = (int)response.StatusCode;
            var description = "unknown";
            int? retryAfter = null;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error_code", out var ec) && ec.TryGetInt32(out var c)) code = c;
                if (root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
                    description = d.GetString() ?? description;
                if (root.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.Object &&
                    p.TryGetProperty("retry_after", out var ra) && ra.TryGetInt32(out var r)) retryAfter = r;
            }

            doc.Dispose();
            throw new TelegramApiException(code, RedactBotToken(description, _token), retryAfter);
        }
    }

    private sealed class ProgressStreamContent(
        Stream stream,
        long maxBytes,
        string mediaKind,
        IProgress<double>? progress) : HttpContent
    {
        private readonly long _totalLength = stream.CanSeek ? stream.Length : -1;

        protected override bool TryComputeLength(out long length)
        {
            if (stream.CanSeek)
            {
                length = stream.Length;
                return true;
            }

            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
        {
            if (stream.CanSeek && stream.Position != 0)
            {
                stream.Position = 0;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long totalSent = 0;
                double lastReported = -1.0;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalSent += read;
                    if (totalSent > maxBytes)
                    {
                        throw new FileTooLargeException(maxBytes, mediaKind);
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (progress is not null && _totalLength > 0)
                    {
                        double fraction = Math.Clamp((double)totalSent / _totalLength, 0.0, 1.0);
                        if (fraction >= 1.0 || fraction - lastReported >= 0.01)
                        {
                            lastReported = fraction;
                            progress.Report(fraction);
                        }
                    }
                }

                if (progress is not null && lastReported < 1.0)
                {
                    progress.Report(1.0);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
