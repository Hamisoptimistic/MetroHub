using System;
using System.IO;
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

public class LiveSegmentStreamTests
{
    [Theory]
    [InlineData("https://rr1.googlevideo.com/videoplayback?itag=315", true, false, true, true)]
    [InlineData("http://127.0.0.1:54321/s/token.webm", true, false, true, false)]
    [InlineData("https://rr1.googlevideo.com/videoplayback?itag=315", true, true, true, false)]
    [InlineData("https://rr1.googlevideo.com/videoplayback?itag=315", false, false, true, false)]
    [InlineData("https://rr1.googlevideo.com/videoplayback?itag=315", true, false, false, false)]
    [InlineData(@"C:\Videos\live.webm", true, false, true, false)]
    public void ShouldUseLiveSegmentStream_ClassifiesTargetsAccurately(
        string path, bool isLive, bool isAudioOnly, bool isLiveSegmentStream, bool expected)
    {
        Assert.Equal(expected, CompositionVideoBackdropHost.ShouldUseLiveSegmentStream(path, isLive, isAudioOnly, isLiveSegmentStream));
    }

    [Fact]
    public async Task ReadAsync_WaitsForLiveWritesAndEndsAtEof()
    {
        using var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 128 * 1024, backCapBytes: 32 * 1024, headPinBytes: 1024);
        byte[] first = [1, 2, 3, 4, 5];
        byte[] second = [6, 7, 8, 9, 10];

        await stream.AppendAsync(first, CancellationToken.None);
        Assert.Equal(first, await ReadExactAsync(stream, 5));

        Task<byte[]> pendingRead = ReadExactAsync(stream, 5);
        await Task.Delay(30);
        Assert.False(pendingRead.IsCompleted);

        await stream.AppendAsync(second, CancellationToken.None);
        Assert.Equal(second, await pendingRead.WaitAsync(TimeSpan.FromSeconds(2)));

        stream.Complete(null);
        Assert.Empty(await ReadExactAsync(stream, 8));
    }

    [Fact]
    public async Task Seek_ReplaysPinnedHeaderAfterPruneAndReturnsEofPastLiveEdge()
    {
        using var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 64 * 1024, backCapBytes: 0, headPinBytes: 16);
        byte[] chunk1 = new byte[40 * 1024];
        byte[] chunk2 = new byte[40 * 1024];
        for (int i = 0; i < 16; i++) chunk1[i] = (byte)(i + 10);

        await stream.AppendAsync(chunk1, CancellationToken.None);
        Assert.Equal(chunk1.Length, (await ReadExactAsync(stream, chunk1.Length)).Length);

        await stream.AppendAsync(chunk2, CancellationToken.None);
        Assert.Equal(chunk2.Length, (await ReadExactAsync(stream, chunk2.Length)).Length);

        // Probe seek far past the live edge (e.g. WebM Cues probe) must return EOF immediately.
        stream.Seek((ulong)(LiveSegmentStream.VirtualLiveSize - 64));
        byte[] probe = await ReadExactAsync(stream, 64).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(probe);

        // Seek(0) still serves the pinned header bytes even after chunk1 was pruned.
        stream.Seek(0);
        byte[] header = await ReadExactAsync(stream, 16);
        Assert.Equal(chunk1[..16], header);
    }

    [Fact]
    public async Task SeekPastLiveEdge_DoesNotPruneBufferedChunks()
    {
        using var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 64 * 1024, backCapBytes: 0, headPinBytes: 16);
        byte[] data = new byte[1024];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 251);

        await stream.AppendAsync(data, CancellationToken.None);

        // Probe seek far past live edge must not wipe unread buffered data.
        stream.Seek((ulong)(LiveSegmentStream.VirtualLiveSize - 64));
        Assert.Empty(await ReadExactAsync(stream, 64).WaitAsync(TimeSpan.FromSeconds(1)));

        stream.Seek(0);
        Assert.Equal(data, await ReadExactAsync(stream, data.Length));
    }

    [Fact]
    public async Task AppendAsync_AppliesBackpressureUntilReaderConsumes()
    {
        using var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 64 * 1024, backCapBytes: 0, headPinBytes: 16);
        byte[] block = new byte[64 * 1024];

        await stream.AppendAsync(block, CancellationToken.None);

        Task blockedWrite = stream.AppendAsync(block, CancellationToken.None).AsTask();
        await Task.Delay(30);
        Assert.False(blockedWrite.IsCompleted);

        Assert.Equal(block.Length, (await ReadExactAsync(stream, block.Length)).Length);
        await blockedWrite.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Dispose_UnblocksWaitingReaderAndWriter()
    {
        var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 64 * 1024, backCapBytes: 0, headPinBytes: 16);
        byte[] block = new byte[64 * 1024];
        await stream.AppendAsync(block, CancellationToken.None);

        Task blockedWrite = stream.AppendAsync(block, CancellationToken.None).AsTask();
        stream.Dispose();

        await blockedWrite.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(await ReadExactAsync(stream, 16).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task ReadAsync_ThrowsIOExceptionAfterProducerError()
    {
        using var stream = new LiveSegmentStream("video/webm", maxBufferBytes: 64 * 1024, backCapBytes: 0, headPinBytes: 16);
        stream.Complete(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<IOException>(() => ReadExactAsync(stream, 16));
    }

    private static async Task<byte[]> ReadExactAsync(IRandomAccessStream stream, int count)
    {
        var buf = new WinBuffer((uint)count);
        IBuffer result = await stream.ReadAsync(buf, (uint)count, InputStreamOptions.None).AsTask();
        return result.Length == 0 ? [] : result.ToArray();
    }
}
