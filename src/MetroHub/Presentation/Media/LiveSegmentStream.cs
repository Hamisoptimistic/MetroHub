using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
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
/// Bounded in-RAM <see cref="IRandomAccessStream"/> fed directly by <see cref="LiveSegmentStitcher"/>.
/// Avoids WinINet disk caching for live WebM/fMP4 streams while pinning the initial header bytes
/// so Media Foundation's <c>Seek(0)</c> probe succeeds and blocking writes apply backpressure when paused.
/// </summary>
internal sealed class LiveSegmentStream : IRandomAccessStream
{
    internal const int DefaultMaxBufferBytes = 24 * 1024 * 1024;
    internal const int DefaultBackCapBytes = 2 * 1024 * 1024;
    internal const int DefaultHeadPinBytes = 256 * 1024;
    internal const int DefaultSlabBytes = 1024 * 1024; // Exact power of 2: zero ArrayPool slack.
    internal const long VirtualLiveSize = 1L << 40; // 1 TiB: finite for signed MF math, huge for live streaming.

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = true,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private struct Chunk(long start, byte[] buffer, int length)
    {
        public long Start = start;
        public byte[] Buffer = buffer;
        public int Length = length;
        public readonly long End => Start + Length;
    }

    private readonly Lock _lock = new();
    private readonly List<Chunk> _chunks = new();
    private readonly byte[] _headPin;
    private readonly int _maxBufferBytes;
    private readonly int _backCapBytes;
    private readonly int _slabBytes;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource? _dataChanged;
    private TaskCompletionSource? _spaceChanged;
    private int _headLen;
    private long _written;
    private long _position;
    private long _bufferedBytes;
    private bool _completed;
    private bool _producerStarted;
    private bool _producerExited;
    private bool _disposed;
    private Exception? _error;

    public string ContentType { get; }
    public ulong Size { get => (ulong)VirtualLiveSize; set => throw new NotSupportedException(); }
    public ulong Position => (ulong)Volatile.Read(ref _position);
    public bool CanRead => true;
    public bool CanWrite => false;

    internal LiveSegmentStream(
        string contentType,
        int maxBufferBytes = DefaultMaxBufferBytes,
        int backCapBytes = DefaultBackCapBytes,
        int headPinBytes = DefaultHeadPinBytes)
    {
        ContentType = contentType;
        _maxBufferBytes = Math.Max(64 * 1024, maxBufferBytes);
        _backCapBytes = Math.Clamp(backCapBytes, 0, _maxBufferBytes / 2);
        _slabBytes = Math.Min(DefaultSlabBytes, _maxBufferBytes);
        _headPin = new byte[Math.Max(0, headPinBytes)];
    }

    public static async Task<LiveSegmentStream?> TryOpenAsync(
        Uri baseUri,
        IReadOnlyDictionary<string, string>? headers,
        bool isMp4Audio,
        LiveSegmentStitcher.LiveSequenceAnchor? anchor,
        CancellationToken ct)
    {
        string contentType = isMp4Audio ? "audio/mp4" : "video/webm";
        var stream = new LiveSegmentStream(contentType);
        CancellationToken producerToken = stream.MarkProducerStarted();

        _ = Task.Run(async () =>
        {
            try
            {
                await LiveSegmentStitcher.RelayAsync(
                    (uri, method, completion, token) => SendRequestAsync(uri, method, headers, completion, token),
                    baseUri,
                    isHead: false,
                    isMp4Audio,
                    anchor,
                    new SinkStream(stream),
                    onHeadersSent: null,
                    producerToken,
                    writeHttpHeaders: false).ConfigureAwait(false);
                stream.Complete(null);
            }
            catch (OperationCanceledException) when (producerToken.IsCancellationRequested)
            {
                stream.Complete(null);
            }
            catch (Exception ex)
            {
                stream.Complete(ex);
            }
            finally
            {
                stream.ReleaseLifetimeCts();
            }
        }, CancellationToken.None);

        try
        {
            await stream._readyTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        lock (stream._lock)
        {
            if (stream._written > 0 && !stream._disposed)
            {
                return stream;
            }
        }

        stream.Dispose();
        return null;
    }

    internal async ValueTask AppendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty) return;
        int offset = 0;

        while (offset < data.Length)
        {
            Task? waitTask = null;
            bool signaledReady = false;
            lock (_lock)
            {
                if (_disposed || _completed) return;
                PruneLocked();

                bool wroteAny = false;
                while (offset < data.Length && (_bufferedBytes < _maxBufferBytes || _chunks.Count == 0))
                {
                    int avail = _bufferedBytes < _maxBufferBytes
                        ? (int)Math.Min(data.Length - offset, _maxBufferBytes - _bufferedBytes)
                        : data.Length - offset;
                    int written = AppendSlabLocked(data.Span.Slice(offset, avail));
                    offset += written;
                    wroteAny = true;
                }

                if (wroteAny)
                {
                    Signal(ref _dataChanged);
                    signaledReady = true;
                }

                if (offset < data.Length)
                {
                    waitTask = GetOrCreateSignal(ref _spaceChanged);
                }
            }

            if (signaledReady)
            {
                _readyTcs.TrySetResult();
            }

            if (waitTask is not null)
            {
                await waitTask.WaitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private int AppendSlabLocked(ReadOnlySpan<byte> src)
    {
        int n;
        if (_chunks.Count > 0 && _chunks[^1].Length < _slabBytes)
        {
            ref Chunk tail = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_chunks)[^1];
            n = Math.Min(src.Length, _slabBytes - tail.Length);
            src[..n].CopyTo(tail.Buffer.AsSpan(tail.Length));
            tail.Length += n;
        }
        else
        {
            n = Math.Min(src.Length, _slabBytes);
            byte[] slab = ArrayPool<byte>.Shared.Rent(_slabBytes);
            src[..n].CopyTo(slab);
            _chunks.Add(new Chunk(_written, slab, n));
        }

        if (_headLen < _headPin.Length && _written == _headLen)
        {
            int copyHead = Math.Min(n, _headPin.Length - _headLen);
            src[..copyHead].CopyTo(_headPin.AsSpan(_headLen));
            _headLen += copyHead;
        }

        _written += n;
        _bufferedBytes += n;
        return n;
    }

    internal void Complete(Exception? error)
    {
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _error ??= error;
            Signal(ref _dataChanged);
            Signal(ref _spaceChanged);
        }
        _readyTcs.TrySetResult();
    }

    public void Seek(ulong position)
    {
        long next = (long)Math.Min(position, (ulong)VirtualLiveSize);
        lock (_lock)
        {
            if (_disposed || next == _position) return;
            _position = next;
            if (PruneLocked())
            {
                Signal(ref _spaceChanged);
            }
        }
    }

    public IInputStream GetInputStreamAt(ulong position) => throw new NotSupportedException();
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public IRandomAccessStream CloneStream() => throw new NotSupportedException();
    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer, uint count, InputStreamOptions options) =>
        AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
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

    private async Task<int> ReadIntoBufferAsync(IBuffer target, int count, InputStreamOptions options, CancellationToken ct)
    {
        bool allowPartial = (options & InputStreamOptions.Partial) != InputStreamOptions.None;
        int totalRead = 0;

        while (totalRead < count)
        {
            ct.ThrowIfCancellationRequested();
            Task? waitTask = null;

            lock (_lock)
            {
                if (_disposed) return totalRead;

                bool pruned = false;
                while (totalRead < count)
                {
                    long pos = _position;
                    int remaining = count - totalRead;

                    if (pos < _headLen)
                    {
                        int n = Math.Min(remaining, _headLen - (int)pos);
                        WindowsRuntimeBufferExtensions.CopyTo(_headPin, (int)pos, target, (uint)totalRead, n);
                        _position = pos + n;
                        totalRead += n;
                    }
                    else if (TryCopyFromChunksLocked(pos, target, (uint)totalRead, remaining, out int copied))
                    {
                        _position = pos + copied;
                        totalRead += copied;
                        pruned |= PruneLocked();
                    }
                    else
                    {
                        break;
                    }
                }

                if (pruned)
                {
                    Signal(ref _spaceChanged);
                }

                if (totalRead >= count || (totalRead > 0 && allowPartial))
                {
                    return totalRead;
                }

                long curPos = _position;
                if (curPos != _written)
                {
                    // Stale backward seek behind pruned window or probe seek past live edge (e.g. WebM Cues).
                    return totalRead;
                }

                if (_completed)
                {
                    if (_error is not null && totalRead == 0)
                    {
                        throw new IOException("Live segment stream failed.", _error);
                    }
                    return totalRead;
                }

                waitTask = GetOrCreateSignal(ref _dataChanged);
            }

            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }

        return totalRead;
    }

    private bool TryCopyFromChunksLocked(long pos, IBuffer target, uint targetOffset, int toRead, out int copied)
    {
        for (int i = 0; i < _chunks.Count; i++)
        {
            Chunk c = _chunks[i];
            if (pos >= c.Start && pos < c.End)
            {
                int rel = (int)(pos - c.Start);
                int n = Math.Min(toRead, c.Length - rel);
                WindowsRuntimeBufferExtensions.CopyTo(c.Buffer, rel, target, targetOffset, n);
                copied = n;
                return true;
            }
            if (c.Start > pos) break;
        }

        copied = 0;
        return false;
    }

    private bool PruneLocked()
    {
        if (_position > _written) return false;
        bool pruned = false;
        long keepFrom = Math.Max(0, _position - _backCapBytes);
        while (_chunks.Count > 0 && _chunks[0].End <= keepFrom)
        {
            Chunk old = _chunks[0];
            _chunks.RemoveAt(0);
            _bufferedBytes -= old.Length;
            ArrayPool<byte>.Shared.Return(old.Buffer);
            pruned = true;
        }
        return pruned;
    }

    private CancellationToken MarkProducerStarted()
    {
        lock (_lock)
        {
            _producerStarted = true;
            return _lifetimeCts.Token;
        }
    }

    private void ReleaseLifetimeCts()
    {
        lock (_lock)
        {
            _producerExited = true;
            if (!_disposed) return;
        }
        Safe.TryIgnore(_lifetimeCts.Dispose, "LiveSegmentStream.DisposeCts");
    }

    public void Dispose()
    {
        bool disposeCtsNow;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _completed = true;
            disposeCtsNow = !_producerStarted || _producerExited;
            foreach (Chunk c in _chunks)
            {
                ArrayPool<byte>.Shared.Return(c.Buffer);
            }
            _chunks.Clear();
            _bufferedBytes = 0;
            Signal(ref _dataChanged);
            Signal(ref _spaceChanged);
        }

        _readyTcs.TrySetResult();
        Safe.TryIgnore(_lifetimeCts.Cancel, "LiveSegmentStream.Cancel");
        if (disposeCtsNow)
        {
            Safe.TryIgnore(_lifetimeCts.Dispose, "LiveSegmentStream.DisposeCts");
        }
    }

    private static Task GetOrCreateSignal(ref TaskCompletionSource? tcs) =>
        (tcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private static void Signal(ref TaskCompletionSource? tcs)
    {
        TaskCompletionSource? prev = tcs;
        tcs = null;
        prev?.TrySetResult();
    }

    private static Task<HttpResponseMessage> SendRequestAsync(
        Uri targetUri,
        HttpMethod method,
        IReadOnlyDictionary<string, string>? headers,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, targetUri);
        try
        {
            if (headers is not null)
            {
                foreach (KeyValuePair<string, string> kv in headers)
                {
                    if (!HttpRingBufferStream.ShouldSkipHeader(kv.Key))
                    {
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
            }

            return SharedHttp.SendAsync(req, completionOption, ct);
        }
        catch
        {
            req.Dispose();
            throw;
        }
    }

    private sealed class SinkStream(LiveSegmentStream owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            owner.AppendAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            owner.AppendAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            owner.AppendAsync(buffer, ct);
    }
}
