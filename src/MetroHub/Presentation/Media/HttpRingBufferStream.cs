using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Services;
using Windows.Foundation;
using Windows.Storage.Streams;

using MetroHub.Core.Media;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Media;

/// <summary>
/// Bounded RAM ring-buffer <see cref="IRandomAccessStream"/> backed by HTTP Range requests.
/// Eliminates WinINet disk cache writes for progressive VOD streams, caps memory via
/// forward/backward watermarks (stopping downloads immediately while paused), and pins
/// small head/tail windows for fast opening and container index reads.
/// </summary>
internal sealed class HttpRingBufferStream : IRandomAccessStream
{
    internal const int DefaultForwardCapBytes = 24 * 1024 * 1024;
    internal const int DefaultBackCapBytes = 8 * 1024 * 1024;
    internal const int DefaultChunkBytes = 1 * 1024 * 1024;
    internal const int DefaultPinBytes = 512 * 1024;

    private static readonly TimeSpan ChunkTimeout = TimeSpan.FromSeconds(15);
    private static readonly int[] RetryBackoffMs = [250, 1000];
    private static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate",
        "Proxy-Authorization", "TE", "Trailers", "Transfer-Encoding", "Upgrade",
        "Accept-Encoding", "Content-Length", "Range", "If-Range"
    };

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 8
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly long _size;
    private readonly int _forwardCap;
    private readonly int _lowWatermark;
    private readonly int _backCap;
    private readonly int _chunkSize;
    private readonly int _pinSize;
    private readonly byte[] _headPin;
    private readonly long _tailStart;
    private byte[]? _tailPin;
    private Task<byte[]?>? _tailLoadTask;

    private readonly Lock _lock = new();
    private readonly List<Chunk> _chunks = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private TaskCompletionSource _stateChanged = NewSignal();
    private CancellationTokenSource? _prefetchCts;
    private long _prefetchGen;
    private long _prefetchCursor;
    private long _position;
    private long _totalNetworkBytes;
    private int _requestCount;
    private bool _lastFetchFailed;
    private bool _prefetchEnded = true;
    private bool _disposed;

    private readonly record struct Chunk(long Start, byte[] Buffer, int Length)
    {
        public long End => Start + Length;
    }

    public string ContentType { get; }
    public long TotalNetworkBytes => Interlocked.Read(ref _totalNetworkBytes);
    public int RequestCount => Volatile.Read(ref _requestCount);

    public ulong Size
    {
        get => (ulong)_size;
        set => throw new NotSupportedException();
    }

    public ulong Position => (ulong)Volatile.Read(ref _position);
    public bool CanRead => true;
    public bool CanWrite => false;

    internal static bool ShouldSkipHeader(string name) =>
        string.IsNullOrWhiteSpace(name) || SkippedHeaders.Contains(name);

    private static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or
                  HttpStatusCode.InternalServerError or
                  HttpStatusCode.BadGateway or
                  HttpStatusCode.ServiceUnavailable or
                  HttpStatusCode.GatewayTimeout;

    private HttpRingBufferStream(
        HttpClient http,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        long size,
        string contentType,
        byte[] headPin,
        int forwardCapBytes,
        int backCapBytes,
        int chunkBytes,
        int pinBytes)
    {
        _http = http;
        _url = url;
        _headers = headers;
        _size = size;
        ContentType = contentType;
        _headPin = headPin;
        _pinSize = pinBytes;
        _tailStart = Math.Max(headPin.Length, size - pinBytes);
        _forwardCap = Math.Max(chunkBytes, forwardCapBytes);
        _lowWatermark = Math.Max(chunkBytes, (_forwardCap * 2) / 3);
        _backCap = Math.Max(0, backCapBytes);
        _chunkSize = Math.Max(64 * 1024, chunkBytes);
        _totalNetworkBytes = headPin.Length;
        _requestCount = 1;

        if (_headPin.Length < _size)
        {
            StartPrefetchLocked(_headPin.Length);
        }
    }

    /// <summary>
    /// Probes <paramref name="url"/> with an initial byte-range request.
    /// Returns <c>null</c> if the server does not support byte ranges, lacks a total length,
    /// or returns a non-video MIME type so the caller can fall back cleanly.
    /// </summary>
    public static Task<HttpRingBufferStream?> TryOpenAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default) =>
        TryOpenAsync(
            SharedHttp,
            url,
            headers,
            DefaultForwardCapBytes,
            DefaultBackCapBytes,
            DefaultChunkBytes,
            DefaultPinBytes,
            ct);

    internal static async Task<HttpRingBufferStream?> TryOpenAsync(
        HttpClient http,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        int forwardCapBytes,
        int backCapBytes,
        int chunkBytes,
        int pinBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            RangeProbeResult? probe = await FetchRangeBytesAsync(http, url, headers, 0, Math.Max(0, pinBytes - 1), ct)
                .ConfigureAwait(false);
            if (probe is null || probe.TotalLength <= 0 || probe.Data.Length == 0)
            {
                return null;
            }

            string? mime = ResolveMimeType(probe.ContentType, uri);
            if (mime is null)
            {
                return null;
            }

            return new HttpRingBufferStream(
                http,
                url,
                headers,
                probe.TotalLength,
                mime,
                probe.Data,
                forwardCapBytes,
                backCapBytes,
                chunkBytes,
                pinBytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "HttpRingBufferStream.TryOpenAsync");
            return null;
        }
    }

    internal static string? ResolveMimeType(string? serverContentType, Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(serverContentType))
        {
            if (serverContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                !serverContentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
            {
                return serverContentType;
            }

            if (!serverContentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        string path = uri.AbsolutePath;
        if (path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) return "video/webm";
        if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)) return "video/mp4";
        if (path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)) return "video/quicktime";
        if (path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) return "video/x-matroska";
        return null;
    }

    public void Seek(ulong position)
    {
        CancellationTokenSource? toCancel = null;
        long next = (long)Math.Min(position, (ulong)_size);
        lock (_lock)
        {
            if (_disposed) return;
            _position = next;
            _lastFetchFailed = false;

            // Tail reads use lazy _tailPin; probePos uses GetContiguousEndLocked so Seek(0)
            // keeps a healthy initial prefetch at _headPin.Length alive while cancelling stale mid-stream reads.
            bool inTailPin = next >= _tailStart && _size > _pinSize;
            if (!inTailPin)
            {
                toCancel = EnsurePrefetchRunningLocked(allowRestartIfMissing: true, probePos: GetContiguousEndLocked(next));
            }
        }

        CancelSafe(toCancel);
    }

    public IInputStream GetInputStreamAt(ulong position) => throw new NotSupportedException();
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public IRandomAccessStream CloneStream() => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer, uint count, InputStreamOptions options)
    {
        return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            int requested = (int)Math.Min(count, Math.Min(buffer.Capacity, int.MaxValue));
            if (requested <= 0)
            {
                buffer.Length = 0;
                return buffer;
            }

            int read = await ReadIntoBufferAsync(buffer, requested, options, ct).ConfigureAwait(false);
            buffer.Length = (uint)read;
            progress.Report((uint)read);
            return buffer;
        });
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) =>
        throw new NotSupportedException();

    public IAsyncOperation<bool> FlushAsync() =>
        throw new NotSupportedException();

    private async Task<int> ReadIntoBufferAsync(IBuffer target, int count, InputStreamOptions options, CancellationToken ct)
    {
        bool allowPartial = (options & InputStreamOptions.Partial) != InputStreamOptions.None;
        int totalRead = 0;

        while (totalRead < count)
        {
            ct.ThrowIfCancellationRequested();

            Task<byte[]?>? tailTask = null;
            Task? waitTask = null;
            CancellationTokenSource? toCancel = null;

            lock (_lock)
            {
                if (_disposed) return totalRead;
                long pos = _position;
                if (pos >= _size) return totalRead;

                int remaining = (int)Math.Min(count - totalRead, _size - pos);

                // 1. Head pin (container header)
                if (pos < _headPin.Length)
                {
                    int n = (int)Math.Min(remaining, _headPin.Length - pos);
                    _headPin.AsBuffer((int)pos, n).CopyTo(0, target, (uint)totalRead, (uint)n);
                    _position = pos + n;
                    totalRead += n;
                    toCancel = EnsurePrefetchRunningLocked(allowRestartIfMissing: false, probePos: _position);
                }
                // 2. Tail pin (lazy-loaded on first seek near EOF for MP4 moov / WebM Cues)
                else if (pos >= _tailStart && _size > _pinSize)
                {
                    if (_tailPin is not null)
                    {
                        int rel = (int)(pos - _tailStart);
                        if (rel >= _tailPin.Length) return totalRead;
                        int n = Math.Min(remaining, _tailPin.Length - rel);
                        _tailPin.AsBuffer(rel, n).CopyTo(0, target, (uint)totalRead, (uint)n);
                        _position = pos + n;
                        totalRead += n;
                    }
                    else
                    {
                        tailTask = GetOrStartTailLoadLocked();
                    }
                }
                // 3. Sliding RAM ring cache
                else if (TryCopyFromChunksLocked(pos, target, (uint)totalRead, remaining, out int copied))
                {
                    _position = pos + copied;
                    totalRead += copied;
                    PruneLocked(_position);
                    toCancel = EnsurePrefetchRunningLocked(allowRestartIfMissing: false, probePos: _position);
                }
                else
                {
                    if (totalRead > 0 && allowPartial)
                    {
                        toCancel = EnsurePrefetchRunningLocked(allowRestartIfMissing: true, probePos: pos);
                    }
                    else if (_prefetchEnded && _lastFetchFailed)
                    {
                        if (totalRead > 0) return totalRead;
                        throw new IOException("HTTP ring-buffer stream fetch failed.");
                    }
                    else
                    {
                        toCancel = EnsurePrefetchRunningLocked(allowRestartIfMissing: true, probePos: pos);
                        waitTask = _stateChanged.Task;
                    }
                }
            }

            CancelSafe(toCancel);

            if (totalRead >= count || (totalRead > 0 && allowPartial))
            {
                return totalRead;
            }

            if (tailTask is not null)
            {
                byte[]? tail;
                try
                {
                    tail = await tailTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }

                if (tail is null)
                {
                    lock (_lock)
                    {
                        if (_disposed) return totalRead;
                    }
                    if (totalRead > 0) return totalRead;
                    throw new IOException("HTTP ring-buffer tail fetch failed.");
                }
                continue;
            }

            if (waitTask is not null)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
                try
                {
                    await waitTask.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && _lifetimeCts.IsCancellationRequested)
                {
                    return totalRead;
                }
            }
        }

        return totalRead;
    }

    private Task<byte[]?> GetOrStartTailLoadLocked()
    {
        if (_tailLoadTask is null)
        {
            _tailLoadTask = LoadTailPinAsync();
        }
        return _tailLoadTask;
    }

    private async Task<byte[]?> LoadTailPinAsync()
    {
        CancellationToken ct = _lifetimeCts.Token;
        try
        {
            int expectedLen = (int)(_size - _tailStart);
            byte[]? assembled = null;
            int filled = 0;

            while (filled < expectedLen)
            {
                RangeProbeResult? res = null;
                for (int attempt = 0; attempt <= RetryBackoffMs.Length; attempt++)
                {
                    try
                    {
                        Interlocked.Increment(ref _requestCount);
                        res = await FetchRangeBytesAsync(_http, _url, _headers, _tailStart + filled, _size - 1, ct, requireTotalLength: false)
                            .ConfigureAwait(false);
                        if (res is { Data.Length: > 0 })
                        {
                            Interlocked.Add(ref _totalNetworkBytes, res.Data.Length);
                            break;
                        }

                        if (res is null || !res.Retryable || attempt == RetryBackoffMs.Length)
                        {
                            return null;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return null;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                    {
                        if (attempt == RetryBackoffMs.Length)
                        {
                            Safe.Ignore(ex, "HttpRingBufferStream.LoadTailPinAsync");
                            return null;
                        }
                    }

                    await Task.Delay(RetryBackoffMs[attempt], ct).ConfigureAwait(false);
                }

                if (res is not { Data.Length: > 0 }) return null;

                if (filled == 0 && res.Data.Length >= expectedLen)
                {
                    assembled = res.Data;
                    break;
                }

                assembled ??= new byte[expectedLen];
                int toCopy = Math.Min(res.Data.Length, expectedLen - filled);
                System.Buffer.BlockCopy(res.Data, 0, assembled, filled, toCopy);
                filled += toCopy;
            }

            lock (_lock)
            {
                if (_disposed) return null;
                _tailPin ??= assembled;
                SignalWaitersLocked();
                return _tailPin;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_lock)
            {
                if (_tailPin is null)
                {
                    _tailLoadTask = null;
                }
            }
        }
    }

    private bool TryCopyFromChunksLocked(long pos, IBuffer target, uint targetOffset, int toRead, out int copied)
    {
        foreach (Chunk c in _chunks)
        {
            if (pos >= c.Start && pos < c.End)
            {
                int rel = (int)(pos - c.Start);
                int n = Math.Min(toRead, c.Length - rel);
                c.Buffer.AsBuffer(rel, n).CopyTo(0, target, targetOffset, (uint)n);
                copied = n;
                return true;
            }
        }

        copied = 0;
        return false;
    }

    private CancellationTokenSource? EnsurePrefetchRunningLocked(bool allowRestartIfMissing, long probePos)
    {
        if (_disposed || _position >= _size) return null;

        bool running = !_prefetchEnded;
        if (running)
        {
            if (!allowRestartIfMissing || IsPrefetchNearLocked(probePos))
            {
                return null;
            }

            CancellationTokenSource? toCancel = _prefetchCts;
            StartPrefetchLocked(GetContiguousEndLocked(_position));
            return toCancel;
        }

        long cursor = GetContiguousEndLocked(_position);
        long limit = GetPrefetchLimitLocked();
        if (cursor >= limit) return null;

        long ahead = cursor - _position;
        if (allowRestartIfMissing || ahead < _lowWatermark)
        {
            StartPrefetchLocked(cursor);
        }

        return null;
    }

    private bool IsPrefetchNearLocked(long pos) =>
        pos >= _prefetchCursor && pos <= _prefetchCursor + _chunkSize;

    private long GetPrefetchLimitLocked() =>
        _tailPin is not null ? _tailStart : _size;

    private void StartPrefetchLocked(long start)
    {
        long limit = GetPrefetchLimitLocked();
        if (start >= limit)
        {
            ++_prefetchGen;
            _prefetchCts = null;
            _prefetchEnded = true;
            SignalWaitersLocked();
            return;
        }

        // Per-loop CTS owned and disposed solely by PrefetchLoopAsync's finally block.
        var loopCts = new CancellationTokenSource();
        long gen = ++_prefetchGen;
        _prefetchCts = loopCts;
        _prefetchCursor = start;
        _prefetchEnded = false;
        _lastFetchFailed = false;

        _ = Task.Run(() => PrefetchLoopAsync(gen, start, loopCts), CancellationToken.None);
    }

    private async Task PrefetchLoopAsync(long gen, long start, CancellationTokenSource loopCts)
    {
        CancellationToken token = loopCts.Token;
        long cursor = start;
        bool failed = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long end;
                lock (_lock)
                {
                    if (_disposed || gen != _prefetchGen) break;
                    PruneLocked(_position);
                    long limit = GetPrefetchLimitLocked();
                    cursor = Math.Max(cursor, GetContiguousEndLocked(cursor));
                    _prefetchCursor = cursor;
                    if (cursor >= limit || cursor - _position >= _forwardCap)
                    {
                        break;
                    }

                    long nextChunkStart = FindNextChunkStartLocked(cursor);
                    long boundedEnd = nextChunkStart > cursor ? nextChunkStart - 1 : limit - 1;
                    end = Math.Min(boundedEnd, Math.Min(limit - 1, cursor + _chunkSize - 1));
                    if (end < cursor) break;
                }

                (byte[]? rented, int length) = await FetchChunkPooledAsync(cursor, end, token).ConfigureAwait(false);
                if (rented is null || length <= 0)
                {
                    failed = !token.IsCancellationRequested;
                    break;
                }

                lock (_lock)
                {
                    if (_disposed || token.IsCancellationRequested || gen != _prefetchGen)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                        break;
                    }

                    InsertChunkLocked(new Chunk(cursor, rented, length));
                    PruneLocked(_position);
                    SignalWaitersLocked();
                }

                cursor += length;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failed = !token.IsCancellationRequested;
            Safe.Ignore(ex, "HttpRingBufferStream.PrefetchLoopAsync");
        }
        finally
        {
            lock (_lock)
            {
                if (gen == _prefetchGen)
                {
                    _prefetchCts = null;
                    _lastFetchFailed = failed;
                    _prefetchEnded = true;
                    SignalWaitersLocked();
                }
            }
            loopCts.Dispose();
        }
    }

    private async Task<(byte[]? Buffer, int Length)> FetchChunkPooledAsync(long from, long to, CancellationToken token)
    {
        int expected = (int)(to - from + 1);
        for (int attempt = 0; attempt <= RetryBackoffMs.Length; attempt++)
        {
            byte[]? rented = null;
            bool retry = false;
            try
            {
                Interlocked.Increment(ref _requestCount);
                using var req = BuildRangeRequest(_url, _headers, from, to);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(ChunkTimeout);
                using HttpResponseMessage resp = await _http
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    if (!IsTransientStatus(resp.StatusCode) || attempt == RetryBackoffMs.Length)
                    {
                        return (null, 0);
                    }
                    retry = true;
                }
                else if (resp.Content.Headers.ContentRange is not { From: var crFrom } || crFrom != from)
                {
                    return (null, 0);
                }
                else
                {
                    // Accept capped 206 responses (e.g. CDN returning 512 KB for a 1 MB request) when length matches header.
                    long? declaredLen = resp.Content.Headers.ContentLength;
                    int targetLen = declaredLen is > 0 && declaredLen.Value < expected
                        ? (int)declaredLen.Value
                        : expected;

                    await using Stream netStream = await resp.Content
                        .ReadAsStreamAsync(timeoutCts.Token)
                        .ConfigureAwait(false);

                    rented = ArrayPool<byte>.Shared.Rent(targetLen);
                    int totalRead = 0;
                    while (totalRead < targetLen)
                    {
                        int n = await netStream
                            .ReadAsync(rented.AsMemory(totalRead, targetLen - totalRead), timeoutCts.Token)
                            .ConfigureAwait(false);
                        if (n == 0) break;
                        totalRead += n;
                    }

                    bool complete = totalRead == targetLen || (declaredLen is null && totalRead > 0);
                    if (complete)
                    {
                        Interlocked.Add(ref _totalNetworkBytes, totalRead);
                        byte[] result = rented;
                        rented = null;
                        return (result, totalRead);
                    }

                    if (attempt == RetryBackoffMs.Length || token.IsCancellationRequested)
                    {
                        return (null, 0);
                    }
                    retry = true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (attempt == RetryBackoffMs.Length)
                {
                    Safe.Ignore(ex, "HttpRingBufferStream.FetchChunkPooledAsync");
                    return (null, 0);
                }
                retry = true;
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            if (retry)
            {
                await Task.Delay(RetryBackoffMs[attempt], token).ConfigureAwait(false);
            }
        }

        return (null, 0);
    }

    private void InsertChunkLocked(Chunk incoming)
    {
        for (int i = _chunks.Count - 1; i >= 0; i--)
        {
            Chunk existing = _chunks[i];
            if (existing.Start <= incoming.Start && existing.End >= incoming.End)
            {
                ArrayPool<byte>.Shared.Return(incoming.Buffer);
                return;
            }

            if (existing.Start >= incoming.Start && existing.End <= incoming.End)
            {
                _chunks.RemoveAt(i);
                ArrayPool<byte>.Shared.Return(existing.Buffer);
            }
        }

        for (int i = 0; i < _chunks.Count; i++)
        {
            if (_chunks[i].Start > incoming.Start)
            {
                _chunks.Insert(i, incoming);
                return;
            }
        }

        _chunks.Add(incoming);
    }

    private long GetContiguousEndLocked(long from)
    {
        long end = from < _headPin.Length ? _headPin.Length : from;
        foreach (Chunk c in _chunks)
        {
            if (c.Start <= end && c.End > end)
            {
                end = c.End;
            }
        }

        return end;
    }

    private long FindNextChunkStartLocked(long from)
    {
        foreach (Chunk c in _chunks)
        {
            if (c.Start > from)
            {
                return c.Start;
            }
        }

        return -1;
    }

    private void PruneLocked(long pos)
    {
        long minKeep = pos - _backCap;
        long maxKeep = pos + _forwardCap + _chunkSize;
        for (int i = _chunks.Count - 1; i >= 0; i--)
        {
            Chunk c = _chunks[i];
            if (c.End < minKeep || c.Start > maxKeep)
            {
                _chunks.RemoveAt(i);
                ArrayPool<byte>.Shared.Return(c.Buffer);
            }
        }
    }

    private void SignalWaitersLocked()
    {
        TaskCompletionSource prev = _stateChanged;
        _stateChanged = NewSignal();
        prev.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void CancelSafe(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
    }

    private static HttpRequestMessage BuildRangeRequest(
        string url,
        IReadOnlyDictionary<string, string>? headers,
        long from,
        long to)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(from, to);
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> kv in headers)
            {
                if (!ShouldSkipHeader(kv.Key))
                {
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
        }

        return req;
    }

    private sealed record RangeProbeResult(
        byte[] Data,
        long TotalLength,
        string? ContentType,
        bool Retryable);

    private static async Task<RangeProbeResult?> FetchRangeBytesAsync(
        HttpClient http,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        long from,
        long to,
        CancellationToken ct,
        bool requireTotalLength = true)
    {
        using var req = BuildRangeRequest(url, headers, from, to);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ChunkTimeout);
        using HttpResponseMessage resp = await http
            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (resp.StatusCode != HttpStatusCode.PartialContent)
        {
            return IsTransientStatus(resp.StatusCode)
                ? new RangeProbeResult([], -1, null, Retryable: true)
                : null;
        }

        if (resp.Content.Headers.ContentRange is not { From: var crFrom } cr || crFrom != from)
        {
            return null;
        }

        if (requireTotalLength && cr.Length is null)
        {
            return null;
        }

        string? contentType = resp.Content.Headers.ContentType?.MediaType;
        byte[] data = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
        return new RangeProbeResult(data, cr.Length ?? -1, contentType, Retryable: false);
    }

    public void Dispose()
    {
        CancellationTokenSource? prefetchToCancel;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _prefetchEnded = true;
            _tailPin = null;
            _tailLoadTask = null;
            prefetchToCancel = _prefetchCts;
            _prefetchCts = null;

            for (int i = _chunks.Count - 1; i >= 0; i--)
            {
                ArrayPool<byte>.Shared.Return(_chunks[i].Buffer);
            }
            _chunks.Clear();

            SignalWaitersLocked();
        }

        CancelSafe(_lifetimeCts);
        CancelSafe(prefetchToCancel);
    }
}
