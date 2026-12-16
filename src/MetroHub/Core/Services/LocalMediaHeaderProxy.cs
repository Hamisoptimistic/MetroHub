using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MetroHub.Core.Services;

/// <summary>
/// Loopback HTTP/1.1 streaming proxy that injects upstream request headers (such as Referer,
/// User-Agent, and Cookies) for Media Foundation playback while relaying range requests cleanly.
/// </summary>
public sealed class LocalMediaHeaderProxy : IAsyncDisposable, IDisposable
{
    private const int StreamChunkSize = 64 * 1024;
    private const int MaxRequestHeaderBytes = 64 * 1024;

    private static readonly Lazy<LocalMediaHeaderProxy> _instance = new(() => new LocalMediaHeaderProxy());
    public static LocalMediaHeaderProxy Instance => _instance.Value;

    private static readonly FrozenSet<string> AllowedExtensions = FrozenSet.ToFrozenSet(
        ["mp4", "m4v", "m4a", "webm", "mkv", "mov", "aac", "mp3"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> SkippedRouteHeaders = FrozenSet.ToFrozenSet(
        [
            "Host",
            "Connection",
            "Keep-Alive",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "TE",
            "Trailers",
            "Transfer-Encoding",
            "Upgrade",
            "Accept-Encoding",
            "Range",
            "If-Range"
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly byte[] MethodNotAllowedResponse =
        "HTTP/1.1 405 Method Not Allowed\r\nAllow: GET, HEAD\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] NotFoundResponse =
        "HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] BadRequestResponse =
        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] BadGatewayResponse =
        "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private readonly Lock _listenerLock = new();
    private readonly ConcurrentDictionary<string, ProxyRoute> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Task> _activeClients = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly HttpClient _httpClient;

    private TcpListener? _listener;
    private int _port;
    private Task? _acceptTask;
    private int _nextClientId;
    private int _disposed;

    public LocalMediaHeaderProxy()
        : this(null)
    {
    }

    internal LocalMediaHeaderProxy(TimeSpan? connectTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static void DisposeIfCreated()
    {
        if (_instance.IsValueCreated)
        {
            _instance.Value.Dispose();
        }
    }

    /// <summary>
    /// Registers an upstream media URI and optional headers, returning a disposable lease whose
    /// <see cref="ProxyStreamLease.LocalUri"/> points to this loopback proxy.
    /// </summary>
    public ProxyStreamLease Register(
        Uri upstreamUri,
        IReadOnlyDictionary<string, string>? headers = null,
        string? fileExtension = null)
    {
        ArgumentNullException.ThrowIfNull(upstreamUri);
        if (!upstreamUri.IsAbsoluteUri ||
            (!string.Equals(upstreamUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(upstreamUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Upstream URI must be an absolute HTTP or HTTPS URI.", nameof(upstreamUri));
        }

        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string normalizedExt = NormalizeExtension(fileExtension);
        string fallbackMime = GetFallbackMimeType(normalizedExt);
        KeyValuePair<string, string>[] sanitizedHeaders = SanitizeRouteHeaders(headers);

        int port;
        lock (_listenerLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            port = EnsureListenerStartedLocked();
            var route = new ProxyRoute(upstreamUri, sanitizedHeaders, fallbackMime, _shutdownCts.Token);
            _routes[token] = route;
        }

        var localUri = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/s/{token}{normalizedExt}");
        return new ProxyStreamLease(this, token, localUri);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        InitiateShutdown();
        DrainBackgroundTasksSync();
        _httpClient.Dispose();
        _shutdownCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        InitiateShutdown();

        Task? acceptTask = _acceptTask;
        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.ConfigureAwait(false);
            }
            catch
            {
                // Shutdown cancellation is expected.
            }
        }

        Task[] active = [.. _activeClients.Values];
        if (active.Length > 0)
        {
            try
            {
                await Task.WhenAll(active).ConfigureAwait(false);
            }
            catch
            {
                // Individual connection tasks handle their own errors.
            }
        }

        _httpClient.Dispose();
        _shutdownCts.Dispose();
    }

    private int EnsureListenerStartedLocked()
    {
        if (_listener is not null)
        {
            return _port;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _shutdownCts.Token));
        return _port;
    }

    private void DrainBackgroundTasksSync()
    {
        var pending = new List<Task>(_activeClients.Count + 1);
        if (_acceptTask is not null)
        {
            pending.Add(_acceptTask);
        }

        foreach (Task clientTask in _activeClients.Values)
        {
            pending.Add(clientTask);
        }

        if (pending.Count > 0)
        {
            Safe.TryIgnore(
                () => Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(2)),
                "LocalMediaHeaderProxy.DrainSync");
        }
    }

    private void Unregister(string token)
    {
        if (_routes.TryRemove(token, out ProxyRoute? route))
        {
            route.Dispose();
        }
    }

    private void InitiateShutdown()
    {
        TcpListener? listener;
        lock (_listenerLock)
        {
            Safe.TryIgnore(_shutdownCts.Cancel, "LocalMediaHeaderProxy.CancelShutdown");
            listener = _listener;
            _listener = null;
        }

        if (listener is not null)
        {
            Safe.TryIgnore(listener.Stop, "LocalMediaHeaderProxy.StopListener");
            Safe.TryIgnore(listener.Dispose, "LocalMediaHeaderProxy.DisposeListener");
        }

        foreach (string key in _routes.Keys)
        {
            if (_routes.TryRemove(key, out ProxyRoute? route))
            {
                route.Dispose();
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken shutdownToken)
    {
        while (!shutdownToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(shutdownToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "LocalMediaHeaderProxy.AcceptLoopAsync");
                break;
            }

            int clientId = Interlocked.Increment(ref _nextClientId);
            Task clientTask = HandleClientAsync(client, shutdownToken);
            _activeClients[clientId] = clientTask;
            _ = clientTask.ContinueWith(
                static (_, state) =>
                {
                    if (state is ValueTuple<ConcurrentDictionary<int, Task>, int> tuple)
                    {
                        tuple.Item1.TryRemove(tuple.Item2, out Task? _);
                    }
                },
                (_activeClients, clientId),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken shutdownToken)
    {
        try
        {
            client.NoDelay = true;
            using TcpClient ownedClient = client;
            await using NetworkStream clientStream = ownedClient.GetStream();

            string? headerBlock;
            try
            {
                headerBlock = await ReadHttpHeaderBlockAsync(clientStream, shutdownToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            if (string.IsNullOrEmpty(headerBlock))
            {
                return;
            }

            if (!TryParseRequest(headerBlock, out string method, out string path, out string? clientRange, out string? clientIfRange))
            {
                await TryWriteFixedResponseAsync(clientStream, BadRequestResponse, shutdownToken).ConfigureAwait(false);
                return;
            }

            bool isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
            bool isGet = !isHead && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
            if (!isGet && !isHead)
            {
                await TryWriteFixedResponseAsync(clientStream, MethodNotAllowedResponse, shutdownToken).ConfigureAwait(false);
                return;
            }

            if (!TryExtractToken(path, out string token) || !_routes.TryGetValue(token, out ProxyRoute? route))
            {
                await TryWriteFixedResponseAsync(clientStream, NotFoundResponse, shutdownToken).ConfigureAwait(false);
                return;
            }

            using CancellationTokenSource? requestCts = route.TryCreateLinkedCts();
            if (requestCts is null)
            {
                await TryWriteFixedResponseAsync(clientStream, NotFoundResponse, shutdownToken).ConfigureAwait(false);
                return;
            }

            await RelayUpstreamAsync(route, isHead, clientRange, clientIfRange, clientStream, requestCts).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Expected when client or shutdown aborts connection.
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "LocalMediaHeaderProxy.HandleClientAsync");
        }
    }

    private async Task RelayUpstreamAsync(
        ProxyRoute route,
        bool isHead,
        string? clientRange,
        string? clientIfRange,
        NetworkStream clientStream,
        CancellationTokenSource requestCts)
    {
        bool headersSent = false;

        try
        {
            using var upstreamReq = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, route.UpstreamUri);
            foreach (KeyValuePair<string, string> header in route.Headers)
            {
                upstreamReq.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (!string.IsNullOrEmpty(clientRange))
            {
                upstreamReq.Headers.TryAddWithoutValidation("Range", SanitizeHeaderValue(clientRange));
            }

            if (!string.IsNullOrEmpty(clientIfRange))
            {
                upstreamReq.Headers.TryAddWithoutValidation("If-Range", SanitizeHeaderValue(clientIfRange));
            }

            using HttpResponseMessage upstreamResp = await _httpClient
                .SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, requestCts.Token)
                .ConfigureAwait(false);

            byte[] responseHeaders = BuildResponseHeaders(upstreamResp, route.FallbackMimeType);
            await clientStream.WriteAsync(responseHeaders, requestCts.Token).ConfigureAwait(false);
            headersSent = true;

            if (isHead)
            {
                await clientStream.FlushAsync(requestCts.Token).ConfigureAwait(false);
                return;
            }

            await using Stream upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamChunkSize);
            try
            {
                while (true)
                {
                    int read = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), requestCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await clientStream.WriteAsync(buffer.AsMemory(0, read), requestCts.Token).ConfigureAwait(false);
                }

                await clientStream.FlushAsync(requestCts.Token).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (!requestCts.IsCancellationRequested)
        {
            if (!headersSent)
            {
                await TryWriteFixedResponseAsync(clientStream, BadGatewayResponse, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Media Foundation frequently aborts probe/seek connections; cancel upstream cleanly.
            Safe.TryIgnore(requestCts.Cancel, "LocalMediaHeaderProxy.CancelAbortedRequest");
        }
        catch (HttpRequestException)
        {
            if (!headersSent)
            {
                await TryWriteFixedResponseAsync(clientStream, BadGatewayResponse, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static byte[] BuildResponseHeaders(HttpResponseMessage upstreamResp, string fallbackMimeType)
    {
        int statusCode = (int)upstreamResp.StatusCode;
        string reason = SanitizeHeaderValue(upstreamResp.ReasonPhrase);
        if (string.IsNullOrEmpty(reason))
        {
            reason = upstreamResp.StatusCode.ToString();
        }

        var sb = new StringBuilder(512);
        sb.Append("HTTP/1.1 ")
          .Append(statusCode.ToString(CultureInfo.InvariantCulture))
          .Append(' ')
          .Append(reason)
          .Append("\r\n");

        string? upstreamMediaType = upstreamResp.Content.Headers.ContentType?.MediaType;
        string contentType = string.IsNullOrWhiteSpace(upstreamMediaType) ||
                             string.Equals(upstreamMediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
            ? fallbackMimeType
            : SanitizeHeaderValue(upstreamResp.Content.Headers.ContentType!.ToString());
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");

        if (upstreamResp.Content.Headers.ContentLength is long contentLength)
        {
            sb.Append("Content-Length: ").Append(contentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        AppendRelayedHeader(sb, "Content-Range", upstreamResp.Content.Headers);

        if (upstreamResp.Headers.TryGetValues("Accept-Ranges", out IEnumerable<string>? acceptRangesValues))
        {
            string joined = SanitizeHeaderValue(string.Join(", ", acceptRangesValues));
            if (!string.IsNullOrEmpty(joined))
            {
                sb.Append("Accept-Ranges: ").Append(joined).Append("\r\n");
            }
        }
        else if (statusCode == (int)HttpStatusCode.PartialContent)
        {
            sb.Append("Accept-Ranges: bytes\r\n");
        }

        AppendRelayedHeader(sb, "ETag", upstreamResp.Headers);
        AppendRelayedHeader(sb, "Last-Modified", upstreamResp.Content.Headers);

        sb.Append("Connection: close\r\n\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static void AppendRelayedHeader(StringBuilder sb, string headerName, System.Net.Http.Headers.HttpHeaders headers)
    {
        if (headers.TryGetValues(headerName, out IEnumerable<string>? values))
        {
            string joined = SanitizeHeaderValue(string.Join(", ", values));
            if (!string.IsNullOrEmpty(joined))
            {
                sb.Append(headerName).Append(": ").Append(joined).Append("\r\n");
            }
        }
    }

    private static async Task<string?> ReadHttpHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int totalRead = 0;
            while (totalRead < MaxRequestHeaderBytes)
            {
                if (totalRead == buffer.Length)
                {
                    int nextSize = Math.Min(buffer.Length * 2, MaxRequestHeaderBytes);
                    if (nextSize <= buffer.Length)
                    {
                        return null;
                    }

                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, grown, 0, totalRead);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                totalRead += read;
                int headerEnd = buffer.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    return Encoding.Latin1.GetString(buffer, 0, headerEnd);
                }
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryParseRequest(
        string headerBlock,
        out string method,
        out string path,
        out string? clientRange,
        out string? clientIfRange)
    {
        method = string.Empty;
        path = string.Empty;
        clientRange = null;
        clientIfRange = null;

        int firstLineEnd = headerBlock.IndexOf("\r\n", StringComparison.Ordinal);
        string requestLine = firstLineEnd >= 0 ? headerBlock[..firstLineEnd] : headerBlock;

        int firstSpace = requestLine.IndexOf(' ');
        if (firstSpace <= 0)
        {
            return false;
        }

        int secondSpace = requestLine.IndexOf(' ', firstSpace + 1);
        if (secondSpace <= firstSpace + 1)
        {
            return false;
        }

        method = requestLine[..firstSpace];
        string target = requestLine[(firstSpace + 1)..secondSpace];
        string version = requestLine[(secondSpace + 1)..];
        if (!version.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out Uri? absoluteTarget))
        {
            target = absoluteTarget.AbsolutePath;
        }

        int queryOrFragmentIdx = target.IndexOfAny(['?', '#']);
        path = queryOrFragmentIdx >= 0 ? target[..queryOrFragmentIdx] : target;

        if (firstLineEnd < 0)
        {
            return true;
        }

        int pos = firstLineEnd + 2;
        while (pos < headerBlock.Length)
        {
            int lineEnd = headerBlock.IndexOf("\r\n", pos, StringComparison.Ordinal);
            ReadOnlySpan<char> line = lineEnd >= 0
                ? headerBlock.AsSpan(pos, lineEnd - pos)
                : headerBlock.AsSpan(pos);

            if (!line.IsEmpty)
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    ReadOnlySpan<char> name = line[..colon].Trim();
                    ReadOnlySpan<char> value = line[(colon + 1)..].Trim();
                    if (name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                    {
                        clientRange = value.ToString();
                    }
                    else if (name.Equals("If-Range", StringComparison.OrdinalIgnoreCase))
                    {
                        clientIfRange = value.ToString();
                    }
                }
            }

            if (lineEnd < 0)
            {
                break;
            }

            pos = lineEnd + 2;
        }

        return true;
    }

    private static bool TryExtractToken(string path, out string token)
    {
        token = string.Empty;
        if (!path.StartsWith("/s/", StringComparison.Ordinal))
        {
            return false;
        }

        string segment = path[3..];
        if (string.IsNullOrEmpty(segment) || segment.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        int dotIndex = segment.IndexOf('.');
        token = dotIndex >= 0 ? segment[..dotIndex] : segment;
        return !string.IsNullOrEmpty(token);
    }

    private static async Task TryWriteFixedResponseAsync(NetworkStream stream, byte[] responseBytes, CancellationToken ct)
    {
        try
        {
            await stream.WriteAsync(responseBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Ignore write failures when client already disconnected.
        }
    }

    private static string NormalizeExtension(string? fileExtension)
    {
        if (string.IsNullOrWhiteSpace(fileExtension))
        {
            return ".mp4";
        }

        string trimmed = fileExtension.Trim().TrimStart('.').ToLowerInvariant();
        return AllowedExtensions.Contains(trimmed) ? $".{trimmed}" : ".mp4";
    }

    private static string GetFallbackMimeType(string normalizedExtension) => normalizedExtension switch
    {
        ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".mp3" => "audio/mpeg",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        _ => "video/mp4"
    };

    private static KeyValuePair<string, string>[] SanitizeRouteHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return [];
        }

        var list = new List<KeyValuePair<string, string>>(headers.Count);
        foreach (KeyValuePair<string, string> kv in headers)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null)
            {
                continue;
            }

            string cleanKey = SanitizeHeaderValue(kv.Key);
            if (string.IsNullOrEmpty(cleanKey) ||
                cleanKey.Contains(':', StringComparison.Ordinal) ||
                cleanKey.IndexOfAny([' ', '\t']) >= 0 ||
                SkippedRouteHeaders.Contains(cleanKey))
            {
                continue;
            }

            string cleanValue = SanitizeHeaderValue(kv.Value);
            list.Add(new KeyValuePair<string, string>(cleanKey, cleanValue));
        }

        return [.. list];
    }

    private static string SanitizeHeaderValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    public sealed class ProxyStreamLease : IDisposable
    {
        private readonly LocalMediaHeaderProxy _proxy;
        private readonly string _token;
        private int _disposed;

        internal ProxyStreamLease(LocalMediaHeaderProxy proxy, string token, Uri localUri)
        {
            _proxy = proxy;
            _token = token;
            LocalUri = localUri;
        }

        public Uri LocalUri { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _proxy.Unregister(_token);
        }
    }

    private sealed class ProxyRoute : IDisposable
    {
        private readonly Lock _ctsLock = new();
        private readonly CancellationTokenSource _cts;
        private bool _disposed;

        public ProxyRoute(
            Uri upstreamUri,
            KeyValuePair<string, string>[] headers,
            string fallbackMimeType,
            CancellationToken shutdownToken)
        {
            UpstreamUri = upstreamUri;
            Headers = headers;
            FallbackMimeType = fallbackMimeType;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        }

        public Uri UpstreamUri { get; }
        public KeyValuePair<string, string>[] Headers { get; }
        public string FallbackMimeType { get; }

        public CancellationTokenSource? TryCreateLinkedCts()
        {
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return null;
                }

                return CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            }
        }

        public void Dispose()
        {
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Safe.TryIgnore(_cts.Cancel, "LocalMediaHeaderProxy.CancelRoute");
                _cts.Dispose();
            }
        }
    }
}
