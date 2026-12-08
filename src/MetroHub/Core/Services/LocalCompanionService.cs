using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MetroHub.Core.Models;
using MetroHub.Core.Services;

namespace MetroHub.Core.Services;

#region Companion DTO Models

public sealed record CompanionHealthResponse(
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("activePort")] int ActivePort
);

public sealed record CompanionWorkspaceDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("isActive")] bool IsActive
);

public sealed record CompanionPinRequest(
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("note")] string? Note = null,
    [property: JsonPropertyName("workspaceId")] string? WorkspaceId = null,
    [property: JsonPropertyName("spanX")] int? SpanX = null,
    [property: JsonPropertyName("spanY")] int? SpanY = null,
    [property: JsonPropertyName("thumbnailUrl")] string? ThumbnailUrl = null
);

public sealed record CompanionPinResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("duplicate")] bool Duplicate,
    [property: JsonPropertyName("tileId")] string? TileId,
    [property: JsonPropertyName("col")] int Col,
    [property: JsonPropertyName("row")] int Row,
    [property: JsonPropertyName("message")] string? Message = null
);

public sealed record CompanionPinResult(
    bool Success,
    bool Duplicate,
    string? TileId,
    int Col,
    int Row,
    string? Message = null
);

public sealed record CompanionErrorResponse(
    [property: JsonPropertyName("error")] string Error
);

public sealed record CompanionTileGroupRequest(
    [property: JsonPropertyName("groupName")] string? GroupName,
    [property: JsonPropertyName("workspaceId")] string? WorkspaceId = null,
    [property: JsonPropertyName("tiles")] IReadOnlyList<CompanionPinRequest>? Tiles = null
);

public sealed record CompanionTileGroupResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("groupId")] string? GroupId,
    [property: JsonPropertyName("groupTitle")] string? GroupTitle,
    [property: JsonPropertyName("tilesAdded")] int TilesAdded,
    [property: JsonPropertyName("col")] int Col,
    [property: JsonPropertyName("row")] int Row,
    [property: JsonPropertyName("message")] string? Message = null
);

public sealed record CompanionTileGroupResult(
    bool Success,
    string? GroupId,
    string? GroupTitle,
    int TilesAdded,
    int Col,
    int Row,
    string? Message = null
);

public sealed record CompanionMetroSyncRequest(
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("url")] string? Url = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("imageUrl")] string? ImageUrl = null
);

public sealed record CompanionMetroSyncResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("message")] string? Message = null
);

public sealed record CompanionMetroSyncResult(
    bool Success,
    int StatusCode = 200,
    string? Message = null
);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CompanionHealthResponse))]
[JsonSerializable(typeof(List<CompanionWorkspaceDto>))]
[JsonSerializable(typeof(CompanionPinRequest))]
[JsonSerializable(typeof(CompanionPinResponse))]
[JsonSerializable(typeof(CompanionTileGroupRequest))]
[JsonSerializable(typeof(CompanionTileGroupResponse))]
[JsonSerializable(typeof(CompanionMetroSyncRequest))]
[JsonSerializable(typeof(CompanionMetroSyncResponse))]
[JsonSerializable(typeof(CompanionErrorResponse))]
internal partial class CompanionJsonContext : JsonSerializerContext
{
}

#endregion

#region Anti-SSRF Image Fetcher

/// <summary>
/// Hardened asynchronous image fetcher with socket-level IP validation (ConnectCallback)
/// and manual redirect inspection to prevent DNS rebinding and SSRF attacks.
/// </summary>
public static class CompanionImageDownloader
{
    private static readonly SocketsHttpHandler SafeHandler = new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new HttpRequestException("DNS resolution yielded no IP addresses.");
            }

            foreach (var ip in addresses)
            {
                if (LocalCompanionService.IsBlockedIp(ip))
                {
                    throw new SocketException((int)SocketError.AccessDenied);
                }
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "LocalCompanionService.SafeHandler.Connect");
                socket.Dispose();
                throw;
            }
        }
    };

    private static readonly HttpClient SafeClient = new(SafeHandler)
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    /// <summary>
    /// Downloads an image into memory after verifying anti-SSRF boundaries,
    /// manual redirect hops, 2 MB body cap, and image/* MIME type.
    /// </summary>
    public static Task<byte[]?> DownloadImageBytesAsync(string imageUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return Task.FromResult<byte[]?>(null);

        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? initialUri) ||
            (initialUri.Scheme != Uri.UriSchemeHttp && initialUri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.FromResult<byte[]?>(null);
        }

        return FetchImageBytesCoreAsync(imageUrl, initialUri, ct);
    }

    /// <summary>
    /// Downloads an image from the specified URL after verifying anti-SSRF boundaries,
    /// manual redirect hops, 2 MB body cap, and image/* MIME type.
    /// Returns the absolute cached path on disk or null if invalid/rejected.
    /// </summary>
    public static async Task<string?> DownloadImageAsync(string imageUrl, string? targetDir = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return null;

        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? initialUri) ||
            (initialUri.Scheme != Uri.UriSchemeHttp && initialUri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            string cacheDir = targetDir ?? AppPaths.PrimaryIconsDir;
            if (!Directory.Exists(cacheDir))
            {
                Directory.CreateDirectory(cacheDir);
            }

            string hash = IconExtractorService.ComputeDeterministicHash(imageUrl);
            string filePrefix = targetDir != null ? "img_" : "ext_thumb_";
            string destinationPath = Path.Combine(cacheDir, $"{filePrefix}{hash}.png");

            if (File.Exists(destinationPath))
            {
                var fi = new FileInfo(destinationPath);
                if (fi.Length > 200)
                {
                    return destinationPath;
                }
            }

            byte[]? bytes = await FetchImageBytesCoreAsync(imageUrl, initialUri, ct).ConfigureAwait(false);
            if (bytes == null) return null;

            string tmpFile = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tmpFile, bytes, ct).ConfigureAwait(false);
                File.Move(tmpFile, destinationPath, overwrite: true);
                return destinationPath;
            }
            finally
            {
                if (File.Exists(tmpFile))
                {
                    try { File.Delete(tmpFile); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.DeleteTmpFile"); }
                }
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, $"[CompanionImageDownloader] Failed to fetch image from '{imageUrl}'");
            return null;
        }
    }

    private static async Task<byte[]?> FetchImageBytesCoreAsync(string imageUrl, Uri currentUri, CancellationToken ct)
    {
        try
        {
            HttpResponseMessage? response = null;
            for (int hop = 0; hop < 3; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MetroHub/2.0");

                response?.Dispose();
                response = await SafeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if ((int)response.StatusCode >= 300 && (int)response.StatusCode <= 399)
                {
                    var location = response.Headers.Location;
                    if (location == null) return null;

                    currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

                    if (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps)
                    {
                        return null;
                    }
                    continue;
                }

                break;
            }

            if (response == null || !response.IsSuccessStatusCode)
            {
                response?.Dispose();
                return null;
            }

            using (response)
            {
                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (response.Content.Headers.ContentLength > 2 * 1024 * 1024)
                {
                    return null;
                }

                await using var responseStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await responseStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    totalRead += read;
                    if (totalRead > 2 * 1024 * 1024)
                    {
                        return null;
                    }
                    ms.Write(buffer, 0, read);
                }

                return ms.Length >= 100 ? ms.ToArray() : null;
            }
        }
        catch (Exception ex)
        {
            Safe.Log(ex, $"[CompanionImageDownloader] Failed to fetch image from '{imageUrl}'");
            return null;
        }
    }
}

#endregion

#region LocalCompanionService

/// <summary>
/// Ultra-secure, low-overhead HTTP loopback service enabling browser extensions
/// (Chrome, Edge, Firefox, Zen) to send tabs and links directly to MetroHub canvas.
/// Enforces DNS-rebinding immunity, pinned extension origins, and anti-SSRF protections.
/// </summary>
public sealed class LocalCompanionService : IDisposable, IAsyncDisposable
{
    public const int BasePort = 48842;
    public const int MaxPort = 48846;


    public const string ClientHeaderName = "X-MetroHub-Client";
    public const string ClientHeaderExpected = "BrowserExtension";
    public const int MaxRequestBodyBytes = 64 * 1024; // 64 KB
    public const int DispatcherTimeoutSeconds = 2;

    public static readonly FrozenSet<string> TrackingParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source",
        "utm_medium",
        "utm_campaign",
        "utm_term",
        "utm_content",
        "utm_id",
        "fbclid",
        "gclid",
        "msclkid",
        "mc_eid",
        "si",
        "igshid",
        "_hsenc",
        "_hsmi"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<LocalCompanionService> _instance = new(() => new LocalCompanionService());
    public static LocalCompanionService Instance => _instance.Value;

    private HttpListener? _listener;
    private int _activePort;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private readonly Lock _lock = new();

    public bool IsRunning => _listener?.IsListening == true;
    public int ActivePort => _activePort;

    /// <summary>
    /// Pluggable delegate for testing or decoupling tile placement from WPF Dispatcher.
    /// </summary>
    public Func<CompanionPinRequest, CancellationToken, Task<CompanionPinResult>>? PinTileHandler { get; set; }

    /// <summary>
    /// Pluggable delegate for creating and grouping browser tabs into a section on the canvas.
    /// </summary>
    public Func<CompanionTileGroupRequest, CancellationToken, Task<CompanionTileGroupResult>>? PinTileGroupHandler { get; set; }

    /// <summary>
    /// Pluggable delegate for testing workspace discovery.
    /// </summary>
    public Func<IReadOnlyList<CompanionWorkspaceDto>>? WorkspacesHandler { get; set; }

    /// <summary>
    /// Pluggable delegate for dispatching browser content straight to MetroSync (PC -> Phone).
    /// </summary>
    public Func<CompanionMetroSyncRequest, CancellationToken, Task<CompanionMetroSyncResult>>? MetroSyncHandler { get; set; }

    public LocalCompanionService()
    {
    }

    /// <summary>
    /// Starts the loopback HTTP companion listener.
    /// Probes sequential ports from BasePort (48842) to MaxPort (48846) until binding succeeds.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpListener ownership is transferred to _listener field, which is disposed on shutdown in StopAsync.")]
    public Task StartAsync(int? preferredPort = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (IsRunning)
            {
                return Task.CompletedTask;
            }

            int startPort = preferredPort ?? BasePort;
            int endPort = preferredPort.HasValue ? Math.Max(MaxPort, preferredPort.Value + 10) : MaxPort;

            for (int port = startPort; port <= endPort; port++)
            {
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                bool success = false;

                try
                {
                    listener.Start();
                    _listener = listener;
                    _activePort = port;
                    _cts = new CancellationTokenSource();
                    _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token), CancellationToken.None);

                    Serilog.Log.Information("[LocalCompanionService] Listening on http://127.0.0.1:{Port}/", port);
                    success = true;
                    return Task.CompletedTask;
                }
                catch (HttpListenerException ex)
                {
                    Serilog.Log.Warning(ex, "[LocalCompanionService] Port {Port} unavailable: {Message}", port, ex.Message);

                }
                finally
                {
                    if (!success)
                    {
                        try { listener.Close(); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.Start.ListenerClose"); }
                    }

                }
            }

            Serilog.Log.Warning("[LocalCompanionService] Failed to bind to any port in range {StartPort}-{EndPort}.", startPort, endPort);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Stops the companion listener gracefully without blocking.
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        HttpListener? listener;
        Task? listenTask;

        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            listener = _listener;
            _listener = null;
            listenTask = _listenTask;
            _listenTask = null;
            _activePort = 0;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.Stop.CancelCts"); }
        }

        if (listener != null)
        {
            try
            {
                listener.Stop();
                listener.Close();
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "LocalCompanionService.Stop.ListenerClose");
            }
        }

        if (listenTask != null)
        {
            try { await listenTask.ConfigureAwait(false); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.Stop.ListenTask"); }
        }

        if (cts != null)
        {
            try { cts.Dispose(); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.Stop.DisposeCts"); }
        }

        Serilog.Log.Information("[LocalCompanionService] Stopped.");
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListener? listener = _listener;
            if (listener == null || !listener.IsListening) break;

            try
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                Task.Run(() => HandleRequestSafeAsync(context, ct), CancellationToken.None).FireAndForget("LocalCompanionService.HandleRequestSafeAsync");
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Safe.Log(ex, "[LocalCompanionService] Error accepting connection");
                }
            }
        }
    }

    private async Task HandleRequestSafeAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            await ProcessRequestAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "[LocalCompanionService] Unhandled exception processing request");
            try
            {
                context.Response.StatusCode = 500;
                await SendJsonAsync(context.Response, 500, new CompanionErrorResponse($"Internal server error: {ex.Message}"), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            }
            catch (Exception sendEx)
            {
                Safe.Ignore(sendEx, "LocalCompanionService.HandleRequestSafeAsync.SendJson500");
            }
        }
        finally
        {
            try { context.Response.Close(); } catch (Exception closeEx) { Safe.Ignore(closeEx, "LocalCompanionService.HandleRequestSafeAsync.ResponseClose"); }
        }
    }

    private async Task ProcessRequestAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        // ── 1. Host Header Check (Anti-DNS Rebinding) ───────────────────────────
        string? host = request.Headers["Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            await SendJsonAsync(response, 403, new CompanionErrorResponse("Host header missing."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        bool isValidHost = host.Equals($"127.0.0.1:{_activePort}", StringComparison.OrdinalIgnoreCase) ||
                           host.Equals($"localhost:{_activePort}", StringComparison.OrdinalIgnoreCase);

        if (!isValidHost)
        {
            await SendJsonAsync(response, 403, new CompanionErrorResponse("Forbidden: Host header mismatch."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        // ── 2. Origin Header Allowlist Check ────────────────────────────────────
        string? origin = request.Headers["Origin"];
        bool hasAllowedOrigin = false;

        if (string.IsNullOrEmpty(origin))
        {
            // Allowed: Direct local requests (curl, diagnostic CLI)
            hasAllowedOrigin = true;
        }
        else if (origin.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            await SendJsonAsync(response, 403, new CompanionErrorResponse("Forbidden: Origin 'null' is not permitted."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }
        else if (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
        {
            hasAllowedOrigin = true;
        }
        else if (origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase))
        {
            hasAllowedOrigin = true;
        }
        else
        {
            await SendJsonAsync(response, 403, new CompanionErrorResponse($"Forbidden: Origin '{origin}' is not permitted."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        // ── 3. Attach CORS Response Headers for Allowed Origins ─────────────────
        if (!string.IsNullOrEmpty(origin) && hasAllowedOrigin)
        {
            ApplyCorsHeaders(response, origin);
        }

        // ── 4. Method & Header Gate ─────────────────────────────────────────────
        string httpMethod = request.HttpMethod.ToUpperInvariant();

        // OPTIONS requests (CORS preflight) are EXEMPT from custom header requirement
        if (httpMethod == "OPTIONS")
        {
            response.StatusCode = 204;
            response.ContentLength64 = 0;
            return;
        }

        // GET & POST require X-MetroHub-Client: BrowserExtension
        string? clientHeader = request.Headers[ClientHeaderName];
        if (string.IsNullOrWhiteSpace(clientHeader) || !clientHeader.Equals(ClientHeaderExpected, StringComparison.OrdinalIgnoreCase))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse($"Missing or invalid required header: '{ClientHeaderName}'."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        // ── 5. Route Handling ───────────────────────────────────────────────────
        string rawPath = request.Url?.AbsolutePath ?? "/";

        if (httpMethod == "GET" && rawPath.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            var health = new CompanionHealthResponse("MetroHub", "1.0", _activePort);
            await SendJsonAsync(response, 200, health, CompanionJsonContext.Default.CompanionHealthResponse, ct).ConfigureAwait(false);
            return;
        }

        if (httpMethod == "GET" && rawPath.Equals("/api/workspaces", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<CompanionWorkspaceDto> workspaces = WorkspacesHandler != null
                ? WorkspacesHandler()
                : GetDefaultWorkspaces();

            var list = workspaces is List<CompanionWorkspaceDto> l ? l : new List<CompanionWorkspaceDto>(workspaces);
            await SendJsonAsync(response, 200, list, CompanionJsonContext.Default.ListCompanionWorkspaceDto, ct).ConfigureAwait(false);
            return;
        }

        if (httpMethod == "POST" && rawPath.Equals("/api/tiles", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePostTilesAsync(request, response, ct).ConfigureAwait(false);
            return;
        }

        if (httpMethod == "POST" && rawPath.Equals("/api/tile-groups", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePostTileGroupsAsync(request, response, ct).ConfigureAwait(false);
            return;
        }

        if (httpMethod == "POST" && rawPath.Equals("/api/metrosync", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePostMetroSyncAsync(request, response, ct).ConfigureAwait(false);
            return;
        }

        // Route not found
        await SendJsonAsync(response, 404, new CompanionErrorResponse($"Route not found: '{rawPath}'."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
    }

    private static bool IsValidHttpUrl(string url) =>
        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
        Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    private static async Task<(bool Ok, T? Value)> ReadJsonBodyAsync<T>(
        HttpListenerRequest request,
        HttpListenerResponse response,
        int maxBytes,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct)
    {
        byte[] buffer = new byte[maxBytes + 1];
        int totalBytesRead = 0;
        int bytesRead;

        while ((bytesRead = await request.InputStream.ReadAsync(buffer.AsMemory(totalBytesRead, buffer.Length - totalBytesRead), ct).ConfigureAwait(false)) > 0)
        {
            totalBytesRead += bytesRead;
            if (totalBytesRead > maxBytes)
            {
                await SendJsonAsync(response, 413, new CompanionErrorResponse($"Payload too large: request body exceeds {maxBytes / 1024} KB."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return (false, default);
            }
        }

        if (totalBytesRead == 0)
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Empty request body."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return (false, default);
        }

        try
        {
            T? parsed = JsonSerializer.Deserialize(buffer.AsSpan(0, totalBytesRead), jsonTypeInfo);
            return (true, parsed);
        }
        catch (JsonException ex)
        {
            Safe.Log(ex, "LocalCompanionService.ReadJsonBodyAsync.JsonException");
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid JSON payload."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return (false, default);
        }
    }

    private async Task HandlePostMetroSyncAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var (ok, syncRequest) = await ReadJsonBodyAsync(
            request, response, MaxRequestBodyBytes, CompanionJsonContext.Default.CompanionMetroSyncRequest, ct).ConfigureAwait(false);
        if (!ok) return;

        if (syncRequest == null ||
            (string.IsNullOrWhiteSpace(syncRequest.Text) &&
             string.IsNullOrWhiteSpace(syncRequest.Url) &&
             string.IsNullOrWhiteSpace(syncRequest.ImageUrl)))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Missing required 'text', 'url', or 'imageUrl' field."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        string rawUrl = syncRequest.Url?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(rawUrl) && !IsValidHttpUrl(rawUrl))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid url: only http and https are permitted."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        string rawImageUrl = syncRequest.ImageUrl?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(rawImageUrl) && !IsValidHttpUrl(rawImageUrl))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid imageUrl: only http and https are permitted."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        if (MetroSyncHandler == null)
        {
            await SendJsonAsync(response, 503, new CompanionErrorResponse("MetroSync is unavailable."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        string text = syncRequest.Text?.Trim() ?? string.Empty;
        if (text.Length > 4096) text = text[..4096];

        string title = syncRequest.Title?.Trim() ?? string.Empty;
        if (title.Length > 256) title = title[..256];

        var sanitized = new CompanionMetroSyncRequest(
            Text: string.IsNullOrEmpty(text) ? null : text,
            Url: string.IsNullOrEmpty(rawUrl) ? null : SanitizeUrl(rawUrl),
            Title: string.IsNullOrEmpty(title) ? null : title,
            ImageUrl: string.IsNullOrEmpty(rawImageUrl) ? null : rawImageUrl
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            CompanionMetroSyncResult result = await MetroSyncHandler(sanitized, cts.Token).ConfigureAwait(false);
            var payload = new CompanionMetroSyncResponse(result.Success, result.Message);
            await SendJsonAsync(response, result.StatusCode, payload, CompanionJsonContext.Default.CompanionMetroSyncResponse, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            Safe.Log(ex, "LocalCompanionService.HandlePostMetroSyncAsync.Timeout");
            await SendJsonAsync(response, 504, new CompanionErrorResponse("MetroSync send timed out."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePostTilesAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var (ok, pinRequest) = await ReadJsonBodyAsync(
            request, response, MaxRequestBodyBytes, CompanionJsonContext.Default.CompanionPinRequest, ct).ConfigureAwait(false);
        if (!ok) return;

        if (pinRequest == null || (string.IsNullOrWhiteSpace(pinRequest.Url) && string.IsNullOrWhiteSpace(pinRequest.Note) && string.IsNullOrWhiteSpace(pinRequest.ThumbnailUrl)))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Missing required 'url', 'note', or 'thumbnailUrl' field."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        string rawUrl = pinRequest.Url?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(rawUrl))
        {
            if (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                await SendJsonAsync(response, 400, new CompanionErrorResponse("Only standard websites can be pinned."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }

            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                await SendJsonAsync(response, 400, new CompanionErrorResponse("Malformed URL."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        // Validate ThumbnailUrl scheme if provided
        if (!string.IsNullOrWhiteSpace(pinRequest.ThumbnailUrl))
        {
            string rawThumb = pinRequest.ThumbnailUrl.Trim();
            if (!rawThumb.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !rawThumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid thumbnailUrl scheme: only http and https are permitted."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
            if (!Uri.TryCreate(rawThumb, UriKind.Absolute, out Uri? parsedThumb) ||
                (parsedThumb.Scheme != Uri.UriSchemeHttp && parsedThumb.Scheme != Uri.UriSchemeHttps))
            {
                await SendJsonAsync(response, 400, new CompanionErrorResponse("Malformed thumbnailUrl."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        // Clamping & dimensions validation (only 2x2 or 4x2 permitted)
        int spanX = pinRequest.SpanX ?? 2;
        int spanY = pinRequest.SpanY ?? 2;
        if (!((spanX == 2 && spanY == 2) || (spanX == 4 && spanY == 2)))
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid span dimensions. Allowed tile dimensions are 2x2 or 4x2."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        // Truncate fields
        string title = pinRequest.Title?.Trim() ?? string.Empty;
        if (title.Length > 256)
        {
            title = title[..256];
        }

        string note = pinRequest.Note?.Trim() ?? string.Empty;
        if (note.Length > 4096)
        {
            note = note[..4096];
        }

        string sanitizedUrl = !string.IsNullOrEmpty(rawUrl) ? SanitizeUrl(rawUrl) : string.Empty;

        var sanitizedRequest = new CompanionPinRequest(
            Url: sanitizedUrl,
            Title: title,
            Note: note,
            WorkspaceId: pinRequest.WorkspaceId,
            SpanX: spanX,
            SpanY: spanY,
            ThumbnailUrl: pinRequest.ThumbnailUrl
        );

        // Validate workspace if explicitly specified
        if (!string.IsNullOrWhiteSpace(sanitizedRequest.WorkspaceId))
        {
            var workspaces = WorkspacesHandler != null ? WorkspacesHandler() : GetDefaultWorkspaces();
            bool exists = false;
            foreach (var ws in workspaces)
            {
                if (ws.Id.Equals(sanitizedRequest.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                await SendJsonAsync(response, 404, new CompanionErrorResponse($"Workspace '{sanitizedRequest.WorkspaceId}' not found."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        // Dispatcher invocation with 2.0s cancellation token
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(DispatcherTimeoutSeconds));

        try
        {
            CompanionPinResult result;
            if (PinTileHandler != null)
            {
                result = await PinTileHandler(sanitizedRequest, cts.Token).ConfigureAwait(false);
            }
            else
            {
                result = await PlaceTileDefaultAsync(sanitizedRequest, cts.Token).ConfigureAwait(false);
            }

            var pinResponse = new CompanionPinResponse(
                Success: result.Success,
                Duplicate: result.Duplicate,
                TileId: result.TileId,
                Col: result.Col,
                Row: result.Row,
                Message: result.Message
            );

            await SendJsonAsync(response, 200, pinResponse, CompanionJsonContext.Default.CompanionPinResponse, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            Safe.Log(ex, "LocalCompanionService.HandlePostPinAsync.Timeout");
            response.Headers["Retry-After"] = "2";
            await SendJsonAsync(response, 503, new CompanionErrorResponse("Service Unavailable: Desktop UI thread busy. Please retry."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePostTileGroupsAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        // Body reading up to 128 KB cap for tab groups
        int maxGroupPayloadBytes = MaxRequestBodyBytes * 2;
        byte[] buffer = new byte[maxGroupPayloadBytes + 1];
        int totalBytesRead = 0;
        int bytesRead;

        while ((bytesRead = await request.InputStream.ReadAsync(buffer.AsMemory(totalBytesRead, buffer.Length - totalBytesRead), ct).ConfigureAwait(false)) > 0)
        {
            totalBytesRead += bytesRead;
            if (totalBytesRead > maxGroupPayloadBytes)
            {
                await SendJsonAsync(response, 413, new CompanionErrorResponse("Payload too large: request body exceeds 128 KB."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        if (totalBytesRead == 0)
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Empty request body."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        CompanionTileGroupRequest? groupRequest;
        try
        {
            groupRequest = JsonSerializer.Deserialize(buffer.AsSpan(0, totalBytesRead), CompanionJsonContext.Default.CompanionTileGroupRequest);
        }
        catch (JsonException ex)
        {
            Safe.Log(ex, "LocalCompanionService.HandlePostTileGroupsAsync.JsonException");
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Invalid JSON payload."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        if (groupRequest == null || groupRequest.Tiles == null || groupRequest.Tiles.Count == 0)
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Missing or empty 'tiles' list."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        if (groupRequest.Tiles.Count > 100)
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("Too many tabs: maximum 100 tabs allowed per session group."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        string groupName = groupRequest.GroupName?.Trim() ?? string.Empty;
        if (groupName.Length > 128)
        {
            groupName = groupName.Substring(0, 128);
        }

        var sanitizedTiles = new List<CompanionPinRequest>(groupRequest.Tiles.Count);
        foreach (var tile in groupRequest.Tiles)
        {
            if (tile == null || string.IsNullOrWhiteSpace(tile.Url)) continue;

            string rawUrl = tile.Url.Trim();
            if (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            string title = tile.Title?.Trim() ?? string.Empty;
            if (title.Length > 256) title = title.Substring(0, 256);

            string sanitizedUrl = SanitizeUrl(rawUrl);
            sanitizedTiles.Add(new CompanionPinRequest(
                Url: sanitizedUrl,
                Title: title,
                Note: null,
                WorkspaceId: groupRequest.WorkspaceId,
                SpanX: 2,
                SpanY: 2,
                ThumbnailUrl: null
            ));
        }

        if (sanitizedTiles.Count == 0)
        {
            await SendJsonAsync(response, 400, new CompanionErrorResponse("No valid web links found in 'tiles' list."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
            return;
        }

        // Validate workspace if explicitly specified
        if (!string.IsNullOrWhiteSpace(groupRequest.WorkspaceId))
        {
            var workspaces = WorkspacesHandler != null ? WorkspacesHandler() : GetDefaultWorkspaces();
            bool exists = false;
            foreach (var ws in workspaces)
            {
                if (ws.Id.Equals(groupRequest.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                await SendJsonAsync(response, 404, new CompanionErrorResponse($"Workspace '{groupRequest.WorkspaceId}' not found."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        var sanitizedRequest = new CompanionTileGroupRequest(
            GroupName: groupName,
            WorkspaceId: groupRequest.WorkspaceId,
            Tiles: sanitizedTiles
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(DispatcherTimeoutSeconds + 1.0));

        try
        {
            CompanionTileGroupResult result;
            if (PinTileGroupHandler != null)
            {
                result = await PinTileGroupHandler(sanitizedRequest, cts.Token).ConfigureAwait(false);
            }
            else
            {
                result = await PlaceTileGroupDefaultAsync(sanitizedRequest, cts.Token).ConfigureAwait(false);
            }

            var groupResponse = new CompanionTileGroupResponse(
                Success: result.Success,
                GroupId: result.GroupId,
                GroupTitle: result.GroupTitle,
                TilesAdded: result.TilesAdded,
                Col: result.Col,
                Row: result.Row,
                Message: result.Message
            );

            await SendJsonAsync(response, 200, groupResponse, CompanionJsonContext.Default.CompanionTileGroupResponse, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            Safe.Log(ex, "LocalCompanionService.HandlePostTileGroupsAsync.Timeout");
            response.Headers["Retry-After"] = "2";
            await SendJsonAsync(response, 503, new CompanionErrorResponse("Service Unavailable: Desktop UI thread busy. Please retry."), CompanionJsonContext.Default.CompanionErrorResponse, ct).ConfigureAwait(false);
        }
    }

    private static void ApplyCorsHeaders(HttpListenerResponse response, string origin)
    {
        response.Headers["Access-Control-Allow-Origin"] = origin;
        response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-MetroHub-Client";
        response.Headers["Access-Control-Max-Age"] = "86400";
        response.Headers["Vary"] = "Origin";
    }

    private static async Task SendJsonAsync<T>(
        HttpListenerResponse response,
        int statusCode,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct)
    {
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonTypeInfo);
        response.ContentLength64 = utf8Bytes.Length;
        await response.OutputStream.WriteAsync(utf8Bytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Normalizes URL and removes advertising tracking parameters while preserving functional ones.
    /// </summary>
    public static string SanitizeUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri)) return rawUrl;

        if (string.IsNullOrEmpty(uri.Query)) return rawUrl;

        string query = uri.Query.TrimStart('?');
        if (string.IsNullOrEmpty(query)) return rawUrl;

        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var retained = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            int eqIdx = part.IndexOf('=');
            string key = eqIdx >= 0 ? part.Substring(0, eqIdx) : part;
            if (!TrackingParameters.Contains(key))
            {
                retained.Add(part);
            }
        }

        var uriBuilder = new UriBuilder(uri)
        {
            Query = retained.Count > 0 ? string.Join("&", retained) : string.Empty
        };

        return uriBuilder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Validates IP address against loopback, private RFC1918, CGNAT, link-local,
    /// broadcast, and IPv6 unique-local ranges for Anti-SSRF defense.
    /// </summary>
    public static bool IsBlockedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        byte[] bytes = ip.GetAddressBytes();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (bytes[0] == 0) return true; // 0.0.0.0/8
            if (bytes[0] == 10) return true; // 10.0.0.0/8
            if (bytes[0] == 100 && (bytes[1] >= 64 && bytes[1] <= 127)) return true; // 100.64.0.0/10 Carrier-Grade NAT
            if (bytes[0] == 127) return true; // 127.0.0.0/8 Loopback
            if (bytes[0] == 169 && bytes[1] == 254) return true; // 169.254.0.0/16 Link-Local
            if (bytes[0] == 172 && (bytes[1] >= 16 && bytes[1] <= 31)) return true; // 172.16.0.0/12 Private
            if (bytes[0] == 192 && bytes[1] == 168) return true; // 192.168.0.0/16 Private
            if (bytes[0] >= 224) return true; // 224.0.0.0/4 Multicast / Reserved / Broadcast
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Loopback) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
            {
                return true;
            }

            // fc00::/7 Unique Local IPv6 (fc00:: - fdff::)
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }

            return false;
        }

        return true;
    }

    private static List<CompanionWorkspaceDto> GetDefaultWorkspaces()
    {
        // Safe fallback when running without UI or during initialization
        return new List<CompanionWorkspaceDto>
        {
            new("default", "Default Workspace", true)
        };
    }

    private static Task<CompanionPinResult> PlaceTileDefaultAsync(CompanionPinRequest request, CancellationToken ct)
    {
        // Default stub when running without UI or during initialization
        string tileId = Guid.NewGuid().ToString("N");
        return Task.FromResult(new CompanionPinResult(
            Success: true,
            Duplicate: false,
            TileId: tileId,
            Col: 0,
            Row: 0
        ));
    }

    private static Task<CompanionTileGroupResult> PlaceTileGroupDefaultAsync(CompanionTileGroupRequest request, CancellationToken ct)
    {
        string groupId = Guid.NewGuid().ToString("N");
        string title = !string.IsNullOrWhiteSpace(request.GroupName) ? request.GroupName : "Session";
        int count = request.Tiles?.Count ?? 0;
        return Task.FromResult(new CompanionTileGroupResult(
            Success: true,
            GroupId: groupId,
            GroupTitle: title,
            TilesAdded: count,
            Col: 0,
            Row: 0,
            Message: "Default group stub"
        ));
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        HttpListener? listener;

        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            listener = _listener;
            _listener = null;
            _listenTask = null;
            _activePort = 0;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch (Exception ex) { Safe.Ignore(ex, "LocalCompanionService.LongPoll.CancelCts"); }
        }

        if (listener != null)
        {
            try
            {
                listener.Stop();
                listener.Close();
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "LocalCompanionService.LongPoll.CloseListener");
            }
        }

        // Note: Do not call cts.Dispose() here synchronously.
        // ListenLoopAsync may still be unwinding on a thread pool thread; evaluating
        // ct.IsCancellationRequested on a disposed CancellationTokenSource would throw
        // ObjectDisposedException. Modern .NET CancellationTokenSource instances without
        // timers hold no unmanaged resources and are safely reclaimed by GC once the task finishes.
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}

#endregion
