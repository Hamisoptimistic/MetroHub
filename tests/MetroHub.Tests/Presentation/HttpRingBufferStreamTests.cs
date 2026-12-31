using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Presentation.Controllers;
using Windows.Storage.Streams;
using Xunit;
using WinBuffer = Windows.Storage.Streams.Buffer;

using MetroHub.Core.Media;

using MetroHub.Presentation.Media;

namespace MetroHub.Tests;

public class HttpRingBufferStreamTests
{
    [Theory]
    [InlineData("https://usher.ttvnw.net/api/channel/hls/test.m3u8", true, false, true, false)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_playlist/index.m3u8", false, false, false, false)]
    [InlineData("https://rr1.googlevideo.com/videoplayback?itag=308", false, false, false, true)]
    [InlineData("http://127.0.0.1:54321/s/token.mp4", false, false, false, true)]
    [InlineData("https://example.com/live.mp4", true, false, false, false)]
    [InlineData("https://example.com/audio.m4a", false, true, false, false)]
    [InlineData(@"C:\Videos\wallpaper.mp4", false, false, false, false)]
    public void HybridRouting_ClassifiesStreamsAccurately(
        string path, bool isLive, bool isAudioOnly, bool expectedAdaptiveLive, bool expectedRingBuffer)
    {
        Assert.Equal(expectedAdaptiveLive, CompositionVideoBackdropHost.ShouldUseAdaptiveLiveHls(path, isLive, isAudioOnly));
        Assert.Equal(expectedRingBuffer, CompositionVideoBackdropHost.ShouldUseRingBuffer(path, isLive, isAudioOnly));
    }

    [Theory]
    [InlineData("video/webm", "https://rr1.googlevideo.com/videoplayback?itag=308", "video/webm")]
    [InlineData("video/mp4", "https://cdn.example.com/stream", "video/mp4")]
    [InlineData("application/octet-stream", "https://cdn.example.com/file.mkv", "video/x-matroska")]
    [InlineData("application/octet-stream", "https://cdn.example.com/file.mov", "video/quicktime")]
    [InlineData("application/vnd.apple.mpegurl", "https://cdn.example.com/playlist.m3u8", null)]
    [InlineData("text/html", "https://cdn.example.com/error.mp4", null)]
    [InlineData("application/octet-stream", "https://cdn.example.com/unknown", null)]
    public void ResolveMimeType_HandlesContentTypeAndFallbackExtensions(
        string contentType, string url, string? expected)
    {
        Assert.Equal(expected, HttpRingBufferStream.ResolveMimeType(contentType, new Uri(url)));
    }

    [Fact]
    public async Task TryOpenAsync_ReturnsNull_WhenServerDoesNotSupportRanges()
    {
        using var http = new HttpClient(new RangeStubHandler(BuildPayload(2048), "video/mp4", supportRanges: false));
        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/video.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.Null(stream);
    }

    [Fact]
    public async Task ReadAndSeek_ServeExactBytesAcrossHeadChunksAndTailPin()
    {
        byte[] payload = BuildPayload(512 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true);
        using var http = new HttpClient(handler);
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = "https://www.bilibili.com/",
            ["Host"] = "evil.example.com",
            ["Accept-Encoding"] = "gzip"
        };

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/video.mp4", headers,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        Assert.Equal((ulong)payload.Length, stream.Size);
        Assert.Equal("video/mp4", stream.ContentType);
        Assert.Equal("https://www.bilibili.com/", handler.LastReferer);
        Assert.False(handler.SawAcceptEncoding);

        byte[] sequential = await ReadAllBytesAsync(stream, 200 * 1024);
        Assert.Equal(payload.AsSpan(0, 200 * 1024).ToArray(), sequential);

        long tailOffset = payload.Length - 1024;
        stream.Seek((ulong)tailOffset);
        byte[] tail = await ReadAllBytesAsync(stream, 1024);
        Assert.Equal(payload.AsSpan((int)tailOffset, 1024).ToArray(), tail);

        stream.Seek(0);
        byte[] headAgain = await ReadAllBytesAsync(stream, 1024);
        Assert.Equal(payload.AsSpan(0, 1024).ToArray(), headAgain);
    }

    [Fact]
    public async Task ReadAndSeek_HandlesCappedShort206Responses()
    {
        byte[] payload = BuildPayload(320 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true, maxRangeBytes: 24 * 1024);
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/capped.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        byte[] data = await ReadAllBytesAsync(stream, 160 * 1024);
        Assert.Equal(payload.AsSpan(0, 160 * 1024).ToArray(), data);
    }

    [Fact]
    public async Task Prefetch_StopsAtForwardCap_InsteadOfDownloadingWholeFile()
    {
        byte[] payload = BuildPayload(1024 * 1024);
        var reachedCap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RangeStubHandler(payload, "video/webm", supportRanges: true)
        {
            OnBytesServed = total =>
            {
                if (total >= 128 * 1024) reachedCap.TrySetResult();
            }
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/big.webm", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        await reachedCap.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        long downloaded = stream.TotalNetworkBytes;
        Assert.InRange(downloaded, 128 * 1024, 256 * 1024);
        Assert.True(downloaded < payload.Length / 2);
    }

    [Fact]
    public async Task SmallFile_FitsInHeadPin_AndLoopsWithoutExtraRequests()
    {
        byte[] payload = BuildPayload(32 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true);
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/loop.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        for (int loop = 0; loop < 3; loop++)
        {
            stream.Seek(0);
            byte[] read = await ReadAllBytesAsync(stream, payload.Length);
            Assert.Equal(payload, read);
        }

        Assert.Equal(1, stream.RequestCount);
    }

    [Fact]
    public async Task SeekBeyondSize_AndReadLargerThanCapacity_StaySafe()
    {
        byte[] payload = BuildPayload(128 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true);
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/video.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        stream.Seek(ulong.MaxValue);
        Assert.Equal((ulong)payload.Length, stream.Position);

        stream.Seek(0);
        var smallBuf = new WinBuffer(64);
        IBuffer res = await stream.ReadAsync(smallBuf, 1024 * 1024, InputStreamOptions.None);
        Assert.Equal(64u, res.Length);
        Assert.Equal(payload.AsSpan(0, 64).ToArray(), res.ToArray());
    }

    [Fact]
    public async Task ConcurrentSeekDuringSlowPrefetch_ReturnsCorrectBytes()
    {
        byte[] payload = BuildPayload(512 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            DelayMsPerChunk = 40
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/seek.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        for (int i = 0; i < 6; i++)
        {
            stream.Seek((ulong)((i % 2 == 0 ? 256 : 128) * 1024));
            await Task.Delay(10);
        }

        const int targetOffset = 300 * 1024;
        stream.Seek(targetOffset);
        byte[] read = await ReadAllBytesAsync(stream, 4096);
        Assert.Equal(payload.AsSpan(targetOffset, 4096).ToArray(), read);
    }

    [Fact]
    public async Task Dispose_UnblocksWaitingReaderAndReturnsEmpty()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            BlockAfterFirstRequest = gate.Task
        };
        using var http = new HttpClient(handler);

        HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/block.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        stream.Seek(64 * 1024);
        var buf = new WinBuffer(1024);
        Task<IBuffer> readTask = stream.ReadAsync(buf, 1024, InputStreamOptions.None).AsTask();
        await Task.Delay(30);

        stream.Dispose();
        IBuffer result = await readTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0u, result.Length);
        gate.TrySetResult();
    }

    [Fact]
    public async Task ReadAsync_FillsFullCountAcrossBoundaries_AndRespectsPartialFlag()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true);
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/boundary.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);

        // InputStreamOptions.None must fill across headPin (64 KB) -> chunk 0 -> chunk 1 in ONE ReadAsync call.
        const int askFull = 140 * 1024;
        var fullBuf = new WinBuffer(askFull);
        IBuffer fullRes = await stream.ReadAsync(fullBuf, askFull, InputStreamOptions.None);
        Assert.Equal((uint)askFull, fullRes.Length);
        Assert.Equal(payload.AsSpan(0, askFull).ToArray(), fullRes.ToArray());

        // InputStreamOptions.Partial may return early after the head pin slice.
        stream.Seek(0);
        const int askPartial = 96 * 1024;
        var partBuf = new WinBuffer(askPartial);
        IBuffer partRes = await stream.ReadAsync(partBuf, askPartial, InputStreamOptions.Partial);
        Assert.InRange(partRes.Length, 1u, (uint)(64 * 1024));
        Assert.Equal(payload.AsSpan(0, (int)partRes.Length).ToArray(), partRes.ToArray());
    }

    [Fact]
    public async Task Transient503_RetriesWithBackoffAndRecovers()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            FailStatusOnceForOffset = (64 * 1024, HttpStatusCode.ServiceUnavailable)
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/retry.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        byte[] data = await ReadAllBytesAsync(stream, 128 * 1024);
        Assert.Equal(payload.AsSpan(0, 128 * 1024).ToArray(), data);
    }

    [Fact]
    public async Task Terminal403_ThrowsIOException_InsteadOfSilentEof()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            PermanentStatusForOffset = (64 * 1024, HttpStatusCode.Forbidden)
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/expired.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        stream.Seek(64 * 1024);
        var buf = new WinBuffer(1024);
        await Assert.ThrowsAsync<IOException>(async () =>
            await stream.ReadAsync(buf, 1024, InputStreamOptions.None));
    }

    [Fact]
    public async Task MismatchedContentRangeStart_FailsInsteadOfServingCorruptBytes()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            ShiftRangeStartBy = 128
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/badproxy.mp4", null,
            forwardCapBytes: 128 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.Null(stream);
    }

    [Fact]
    public async Task ConcurrentTailReads_ShareSingleTailRequest()
    {
        byte[] payload = BuildPayload(256 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true)
        {
            DelayMsPerChunk = 50
        };
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/tail.mp4", null,
            forwardCapBytes: 64 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        long tailOffset = payload.Length - 1024;
        stream.Seek((ulong)tailOffset);
        Task<IBuffer> r1 = stream.ReadAsync(new WinBuffer(512), 512, InputStreamOptions.None).AsTask();
        Task<IBuffer> r2 = stream.ReadAsync(new WinBuffer(512), 512, InputStreamOptions.None).AsTask();
        await Task.WhenAll(r1, r2);

        Assert.Equal(1, handler.TailRequestCount(payload.Length - 64 * 1024));
    }

    [Fact]
    public async Task CappedTail206_AssemblesFullTailWithoutPrematureEof()
    {
        byte[] payload = BuildPayload(320 * 1024);
        var handler = new RangeStubHandler(payload, "video/mp4", supportRanges: true, maxRangeBytes: 24 * 1024);
        using var http = new HttpClient(handler);

        using HttpRingBufferStream? stream = await HttpRingBufferStream.TryOpenAsync(
            http, "https://example.com/capped-tail.mp4", null,
            forwardCapBytes: 64 * 1024, backCapBytes: 64 * 1024, chunkBytes: 64 * 1024, pinBytes: 64 * 1024,
            CancellationToken.None);

        Assert.NotNull(stream);
        int tailStart = payload.Length - 64 * 1024;
        stream.Seek((ulong)tailStart);
        byte[] tail = await ReadAllBytesAsync(stream, 64 * 1024);
        Assert.Equal(payload.AsSpan(tailStart, 64 * 1024).ToArray(), tail);
    }

    private static byte[] BuildPayload(int size)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        }
        return data;
    }

    private static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream, int count)
    {
        using var ms = new MemoryStream(count);
        while (ms.Length < count)
        {
            uint ask = (uint)Math.Min(16384, count - ms.Length);
            var winBuf = new WinBuffer(ask);
            IBuffer result = await stream.ReadAsync(winBuf, ask, InputStreamOptions.None);
            if (result.Length == 0) break;
            ms.Write(result.ToArray(), 0, (int)result.Length);
        }
        return ms.ToArray();
    }

    private sealed class RangeStubHandler(
        byte[] payload,
        string contentType,
        bool supportRanges,
        int? maxRangeBytes = null) : HttpMessageHandler
    {
        private int _calls;
        private long _servedBytes;
        private int _failedOnce;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _rangeStartCounts = new();

        public string? LastReferer { get; private set; }
        public bool SawAcceptEncoding { get; private set; }
        public int DelayMsPerChunk { get; init; }
        public Task? BlockAfterFirstRequest { get; init; }
        public Action<long>? OnBytesServed { get; init; }
        public (long Offset, HttpStatusCode Status)? FailStatusOnceForOffset { get; init; }
        public (long Offset, HttpStatusCode Status)? PermanentStatusForOffset { get; init; }
        public int ShiftRangeStartBy { get; init; }

        public int TailRequestCount(long tailStart) => _rangeStartCounts.GetValueOrDefault(tailStart);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int callIndex = Interlocked.Increment(ref _calls);
            LastReferer = request.Headers.Referrer?.ToString();
            if (request.Headers.AcceptEncoding.Count > 0) SawAcceptEncoding = true;

            if (callIndex > 1)
            {
                if (BlockAfterFirstRequest is not null)
                {
                    await BlockAfterFirstRequest.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                if (DelayMsPerChunk > 0)
                {
                    await Task.Delay(DelayMsPerChunk, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!supportRanges || request.Headers.Range is null)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
                ok.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                return ok;
            }

            RangeItemHeaderValue range = request.Headers.Range.Ranges.First();
            long from = range.From ?? 0;
            long to = Math.Min(payload.Length - 1, range.To ?? (payload.Length - 1));
            _rangeStartCounts.AddOrUpdate(from, 1, (_, c) => c + 1);

            if (PermanentStatusForOffset is { } perm && from == perm.Offset)
            {
                return new HttpResponseMessage(perm.Status);
            }

            if (FailStatusOnceForOffset is { } once && from == once.Offset && Interlocked.Exchange(ref _failedOnce, 1) == 0)
            {
                return new HttpResponseMessage(once.Status);
            }

            if (maxRangeBytes.HasValue && to - from + 1 > maxRangeBytes.Value)
            {
                to = from + maxRangeBytes.Value - 1;
            }

            int len = (int)Math.Max(0, to - from + 1);
            var slice = new byte[len];
            System.Buffer.BlockCopy(payload, (int)from, slice, 0, len);

            long total = Interlocked.Add(ref _servedBytes, len);
            OnBytesServed?.Invoke(total);

            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            long reportedFrom = Math.Min(payload.Length - 1, from + ShiftRangeStartBy);
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(reportedFrom, Math.Min(payload.Length - 1, to + ShiftRangeStartBy), payload.Length);
            return resp;
        }
    }
}
