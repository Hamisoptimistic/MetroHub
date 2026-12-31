using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MetroHub.Core.Services;
using Xunit;

using MetroHub.Core.Media;

namespace MetroHub.Tests;

public sealed class LocalMediaHeaderProxyTests
{
    [Fact]
    public async Task HeadRequest_RelaysStatusAndFallbackMime_ForwardsSanitizedHeaders_AndSendsNoBody()
    {
        var capturedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? capturedMethod = null;

        await using var upstream = new MockUpstreamServer(async (request, stream, ct) =>
        {
            capturedMethod = request.Method;
            foreach (KeyValuePair<string, string> kv in request.Headers)
            {
                capturedHeaders[kv.Key] = kv.Value;
            }

            byte[] response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/octet-stream\r\n" +
                "Content-Length: 1024\r\n" +
                "ETag: \"abc123\"\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(response, ct);
        });

        await using var proxy = new LocalMediaHeaderProxy();
        var routeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://example.com/watch",
            ["User-Agent"] = "MetroHubTest/1.0",
            ["Accept-Encoding"] = "gzip, deflate",
            ["Host"] = "spoofed.invalid",
            ["Range"] = "bytes=0-1"
        };

        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri, routeHeaders, ".mp4");
        using var client = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Head, lease.LocalUri);
        using HttpResponseMessage resp = await client.SendAsync(req);

        Assert.Equal("HEAD", capturedMethod);
        Assert.Equal("https://example.com/watch", capturedHeaders["Referer"]);
        Assert.Equal("MetroHubTest/1.0", capturedHeaders["User-Agent"]);
        Assert.False(capturedHeaders.ContainsKey("Accept-Encoding"));
        Assert.False(capturedHeaders.ContainsKey("Range"));
        Assert.NotEqual("spoofed.invalid", capturedHeaders["Host"]);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1024L, resp.Content.Headers.ContentLength);
        Assert.Equal("video/mp4", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("\"abc123\"", resp.Headers.ETag?.Tag);
        Assert.Contains("close", resp.Headers.Connection);

        byte[] body = await resp.Content.ReadAsByteArrayAsync();
        Assert.Empty(body);
    }

    [Fact]
    public async Task GetWithRange_Returns206_ContentRange_AndExactSlice()
    {
        byte[] fullPayload = "0123456789"u8.ToArray();
        string? capturedRange = null;

        await using var upstream = new MockUpstreamServer(async (request, stream, ct) =>
        {
            request.Headers.TryGetValue("Range", out capturedRange);
            byte[] slice = fullPayload[2..6];
            byte[] headers = Encoding.ASCII.GetBytes(
                "HTTP/1.1 206 Partial Content\r\n" +
                "Content-Type: video/mp4\r\n" +
                "Content-Range: bytes 2-5/10\r\n" +
                "Content-Length: 4\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct);
            await stream.WriteAsync(slice, ct);
        });

        await using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri);

        using var client = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, lease.LocalUri);
        req.Headers.TryAddWithoutValidation("Range", "bytes=2-5");
        using HttpResponseMessage resp = await client.SendAsync(req);

        Assert.Equal("bytes=2-5", capturedRange);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal("bytes 2-5/10", resp.Content.Headers.ContentRange?.ToString());
        Assert.Contains("bytes", resp.Headers.AcceptRanges);

        byte[] body = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal("2345"u8.ToArray(), body);
    }

    [Fact]
    public async Task UnknownOrDisposedLease_Returns404()
    {
        await using var upstream = new MockUpstreamServer(static (_, _, _) => Task.CompletedTask);
        await using var proxy = new LocalMediaHeaderProxy();

        LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri);
        Uri leasedUri = lease.LocalUri;
        var unknownUri = new Uri($"http://127.0.0.1:{leasedUri.Port}/s/00000000000000000000000000000000.mp4");

        using var client = new HttpClient();

        using HttpResponseMessage unknownResp = await client.GetAsync(unknownUri);
        Assert.Equal(HttpStatusCode.NotFound, unknownResp.StatusCode);

        lease.Dispose();
        lease.Dispose(); // Idempotent dispose check.

        using HttpResponseMessage disposedResp = await client.GetAsync(leasedUri);
        Assert.Equal(HttpStatusCode.NotFound, disposedResp.StatusCode);
    }

    [Fact]
    public async Task NonGetOrHeadMethod_Returns405()
    {
        await using var upstream = new MockUpstreamServer(static (_, _, _) => Task.CompletedTask);
        await using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri);

        using var client = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, lease.LocalUri);
        using HttpResponseMessage resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, resp.StatusCode);
    }

    [Fact]
    public async Task ClientAbortMidStream_CancelsUpstreamCleanly_AndDisposeAsyncCompletes()
    {
        var upstreamDisconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var upstream = new MockUpstreamServer(async (_, stream, ct) =>
        {
            byte[] headers = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: video/mp4\r\n" +
                "Content-Length: 104857600\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct);

            byte[] chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'A');
            try
            {
                for (int i = 0; i < 1600; i++)
                {
                    await stream.WriteAsync(chunk, ct);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                upstreamDisconnected.TrySetResult(true);
            }
        });

        await using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri);

        using (var rawClient = new TcpClient())
        {
            await rawClient.ConnectAsync(IPAddress.Loopback, lease.LocalUri.Port);
            rawClient.LingerState = new LingerOption(enable: true, seconds: 0);

            await using NetworkStream ns = rawClient.GetStream();
            byte[] reqBytes = Encoding.ASCII.GetBytes(
                $"GET {lease.LocalUri.AbsolutePath} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(reqBytes);

            byte[] readBuf = new byte[4096];
            int firstRead = await ns.ReadAsync(readBuf);
            Assert.True(firstRead > 0);
        }

        bool stopped = await upstreamDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(stopped);

        await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UpstreamConnectTimeout_Returns502BadGateway()
    {
        await using var proxy = new LocalMediaHeaderProxy(connectTimeout: TimeSpan.FromMilliseconds(120));
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(new Uri("http://192.0.2.1:8080/video.mp4"));

        using var client = new HttpClient();
        using HttpResponseMessage resp = await client.GetAsync(lease.LocalUri);

        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
    }

    [Fact]
    public void SynchronousDispose_CompletesCleanlyAndRejectsSubsequentRegister()
    {
        using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(new Uri("http://127.0.0.1:9/video.mp4"));

        proxy.Dispose();

        Assert.Throws<ObjectDisposedException>(() => proxy.Register(new Uri("http://127.0.0.1:9/other.mp4")));
    }

    [Fact]
    public async Task Proxy_DoesNotLeakSetCookieAcrossRequests()
    {
        var seenCookies = new List<string?>();
        await using var upstream = new MockUpstreamServer(async (req, stream, ct) =>
        {
            seenCookies.Add(req.Headers.TryGetValue("Cookie", out string? c) ? c : null);
            byte[] resp = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Set-Cookie: session=secret; Path=/\r\n" +
                "Content-Length: 2\r\n" +
                "Connection: close\r\n\r\nOK");
            await stream.WriteAsync(resp, ct);
        });

        await using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease1 = proxy.Register(upstream.BaseUri);
        using LocalMediaHeaderProxy.ProxyStreamLease lease2 = proxy.Register(upstream.BaseUri);

        using var client = new HttpClient();
        Assert.Equal("OK", await client.GetStringAsync(lease1.LocalUri));
        Assert.Equal("OK", await client.GetStringAsync(lease2.LocalUri));

        Assert.Equal([null, null], seenCookies);
    }

    [Theory]
    [InlineData(403, "Forbidden")]
    [InlineData(567, "Bilibili Mirror Rejected")]
    public async Task UpstreamUnboundedRejection_FallsBackToBoundedChunksAndStreamsFullBody(int rejectStatus, string rejectReason)
    {
        byte[] payload = new byte[(5 * 1024 * 1024) + 512];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        await using var upstream = new MockUpstreamServer(async (req, stream, ct) =>
        {
            if (!req.Headers.TryGetValue("Range", out string? range) ||
                !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                byte[] rejected = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {rejectStatus} {rejectReason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(rejected, ct);
                return;
            }

            string[] parts = range[6..].Split('-');
            if (!long.TryParse(parts[0], out long start) ||
                parts.Length < 2 ||
                !long.TryParse(parts[1], out long end) ||
                end - start + 1 > 4 * 1024 * 1024)
            {
                byte[] rejected = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {rejectStatus} {rejectReason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(rejected, ct);
                return;
            }

            end = Math.Min(end, payload.Length - 1);
            int len = (int)(end - start + 1);
            byte[] hdr = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 206 Partial Content\r\n" +
                $"Content-Type: video/mp4\r\n" +
                $"Content-Length: {len}\r\n" +
                $"Content-Range: bytes {start}-{end}/{payload.Length}\r\n" +
                $"Connection: close\r\n\r\n");
            await stream.WriteAsync(hdr, ct);
            await stream.WriteAsync(payload.AsMemory((int)start, len), ct);
        });

        await using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(upstream.BaseUri);

        using var client = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, lease.LocalUri);
        req.Headers.TryAddWithoutValidation("Range", "bytes=100-");
        using HttpResponseMessage resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal($"bytes 100-{payload.Length - 1}/{payload.Length}", resp.Content.Headers.ContentRange?.ToString());
        byte[] actual = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(payload.AsSpan(100).ToArray(), actual);
    }

    private sealed record UpstreamRequest(string Method, string Target, Dictionary<string, string> Headers);

    private sealed class MockUpstreamServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<UpstreamRequest, NetworkStream, CancellationToken, Task> _handler;
        private readonly Task _acceptTask;

        public MockUpstreamServer(Func<UpstreamRequest, NetworkStream, CancellationToken, Task> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}/stream.mp4");
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public Uri BaseUri { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using TcpClient owned = client;
                        await using NetworkStream stream = owned.GetStream();
                        UpstreamRequest? req = await ReadRequestAsync(stream, _cts.Token);
                        if (req is not null)
                        {
                            await _handler(req, stream, _cts.Token);
                        }
                    }
                    catch
                    {
                        // Ignore teardown errors inside test mock server.
                    }
                });
            }
        }

        private static async Task<UpstreamRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] buf = new byte[16384];
            int total = 0;
            while (total < buf.Length)
            {
                int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
                if (read == 0)
                {
                    return null;
                }

                total += read;
                int endIdx = buf.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
                if (endIdx >= 0)
                {
                    string raw = Encoding.Latin1.GetString(buf, 0, endIdx);
                    string[] lines = raw.Split("\r\n", StringSplitOptions.None);
                    string[] parts = lines[0].Split(' ', 3);
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                        }
                    }

                    return new UpstreamRequest(parts[0], parts[1], headers);
                }
            }

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Dispose();
            try
            {
                await _acceptTask;
            }
            catch
            {
                // Expected on cancel.
            }

            _cts.Dispose();
        }
    }

    [Fact]
    public async Task Register_LiveWebmSegmentStream_StitchesSequentialSegmentsAndRebasesTimecodes()
    {
        byte[] seg10 = BuildTestWebmSegment(timecodeMs: 50_000, includeDuration: true, blockPayload: [0x11, 0x22]);
        byte[] seg11 = BuildTestWebmSegment(timecodeMs: 55_000, includeDuration: true, blockPayload: [0x33, 0x44, 0x55]);

        await using var upstream = new MockUpstreamServer(async (req, stream, ct) =>
        {
            if (!req.Target.Contains("sq=", StringComparison.Ordinal))
            {
                byte[] hdr = "HTTP/1.1 200 OK\r\nContent-Type: video/webm\r\nX-Head-Seqnum: 12\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                await stream.WriteAsync(hdr, ct);
                return;
            }

            if (req.Target.Contains("sq=10", StringComparison.Ordinal))
            {
                byte[] hdr = Encoding.Latin1.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: video/webm\r\nContent-Length: {seg10.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdr, ct);
                await stream.WriteAsync(seg10, ct);
                return;
            }

            if (req.Target.Contains("sq=11", StringComparison.Ordinal))
            {
                byte[] hdr = Encoding.Latin1.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: video/webm\r\nContent-Length: {seg11.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdr, ct);
                await stream.WriteAsync(seg11, ct);
                return;
            }

            byte[] gone = "HTTP/1.1 410 Gone\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
            await stream.WriteAsync(gone, ct);
        });

        using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(
            new Uri(upstream.BaseUri, "/videoplayback?id=test"),
            fileExtension: "webm",
            isLiveSegmentStream: true);

        using var client = new HttpClient();
        using HttpResponseMessage resp = await client.GetAsync(lease.LocalUri, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("video/webm", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("none", string.Join(",", resp.Headers.AcceptRanges));
        Assert.True(resp.Headers.CacheControl?.NoStore);

        byte[] output = await resp.Content.ReadAsByteArrayAsync();

        // Starts with EBML header (1A 45 DF A3) and appears only once (seg11 headers stripped)
        Assert.True(output.AsSpan().StartsWith(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }));
        Assert.Equal(-1, output.AsSpan(4).IndexOf(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }));

        // Segment size patched to unknown-size (01 FF FF FF FF FF FF FF) and Duration (44 89) voided
        Assert.True(output.AsSpan().IndexOf(new byte[] { 0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }) >= 0);
        Assert.Equal(-1, output.AsSpan().IndexOf(new byte[] { 0x44, 0x89 }));

        // Two clusters present, first rebased to timecode=0, second rebased to timecode=5000 (0x1388)
        ReadOnlySpan<byte> clusterId = [0x1F, 0x43, 0xB6, 0x75];
        int firstCluster = output.AsSpan().IndexOf(clusterId);
        Assert.True(firstCluster > 0);
        int secondClusterOffset = output.AsSpan(firstCluster + 4).IndexOf(clusterId);
        Assert.True(secondClusterOffset > 0);
        int secondCluster = firstCluster + 4 + secondClusterOffset;

        Assert.Equal(0UL, ReadClusterTimecode(output.AsSpan(firstCluster)));
        Assert.Equal(5_000UL, ReadClusterTimecode(output.AsSpan(secondCluster)));
    }

    private static ulong ReadClusterTimecode(ReadOnlySpan<byte> clusterSpan)
    {
        // Test clusters use 4-byte ID + 8-byte unknown size, followed by E7 88 <8-byte uint64>
        Assert.Equal((byte)0xE7, clusterSpan[12]);
        Assert.Equal((byte)0x88, clusterSpan[13]);
        ulong val = 0;
        for (int i = 0; i < 8; i++)
        {
            val = (val << 8) | clusterSpan[14 + i];
        }
        return val;
    }

    private static byte[] BuildTestWebmSegment(ulong timecodeMs, bool includeDuration, byte[] blockPayload)
    {
        using var ms = new MemoryStream();
        // EBML (1A 45 DF A3), size 4 (0x84), dummy 4 bytes
        ms.Write([0x1A, 0x45, 0xDF, 0xA3, 0x84, 0x42, 0x86, 0x81, 0x01]);

        // Info (15 49 A9 66) with optional Duration (44 89)
        byte[] infoPayload = includeDuration
            ? [0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40, 0x44, 0x89, 0x84, 0x45, 0x9C, 0x40, 0x00]
            : [0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40];

        // Cluster (1F 43 B6 75) unknown size (01 FF FF FF FF FF FF FF) + Timecode (E7 88 <8 bytes>) + SimpleBlock (A3)
        int clusterLen = 12 + 10 + 2 + blockPayload.Length;
        long segPayloadLen = (2 + infoPayload.Length + 4) + clusterLen;

        // Segment (18 53 80 67) with finite 8-byte VINT size so patching is tested too
        ms.Write([0x18, 0x53, 0x80, 0x67]);
        Span<byte> segSize = stackalloc byte[8];
        long v = segPayloadLen;
        for (int i = 7; i >= 0; i--) { segSize[i] = (byte)(v & 0xFF); v >>= 8; }
        segSize[0] |= 0x01;
        ms.Write(segSize);

        // Info
        ms.Write([0x15, 0x49, 0xA9, 0x66]);
        ms.WriteByte((byte)(0x80 | infoPayload.Length));
        ms.Write(infoPayload);

        // Cluster
        ms.Write([0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        ms.Write([0xE7, 0x88]);
        Span<byte> tcBytes = stackalloc byte[8];
        ulong tc = timecodeMs;
        for (int i = 7; i >= 0; i--) { tcBytes[i] = (byte)(tc & 0xFF); tc >>= 8; }
        ms.Write(tcBytes);

        // SimpleBlock
        ms.WriteByte(0xA3);
        ms.WriteByte((byte)(0x80 | blockPayload.Length));
        ms.Write(blockPayload);
        return ms.ToArray();
    }

    [Fact]
    public async Task Register_LiveMp4AudioSegmentStream_StitchesMoofMdatAndRebasesTfdt()
    {
        byte[] seg10 = BuildTestMp4AudioSegment(baseDecodeTime: 198_828_130_304UL, seqNum: 99, payload: [0xAA, 0xBB]);
        byte[] seg11 = BuildTestMp4AudioSegment(baseDecodeTime: 198_828_351_488UL, seqNum: 100, payload: [0xCC, 0xDD, 0xEE]);

        await using var upstream = new MockUpstreamServer(async (req, stream, ct) =>
        {
            if (!req.Target.Contains("sq=", StringComparison.Ordinal))
            {
                byte[] hdr = "HTTP/1.1 200 OK\r\nContent-Type: audio/mp4\r\nX-Head-Seqnum: 12\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                await stream.WriteAsync(hdr, ct);
                return;
            }

            if (req.Target.Contains("sq=10", StringComparison.Ordinal))
            {
                byte[] hdr = Encoding.Latin1.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/mp4\r\nContent-Length: {seg10.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdr, ct);
                await stream.WriteAsync(seg10, ct);
                return;
            }

            if (req.Target.Contains("sq=11", StringComparison.Ordinal))
            {
                byte[] hdr = Encoding.Latin1.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/mp4\r\nContent-Length: {seg11.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdr, ct);
                await stream.WriteAsync(seg11, ct);
                return;
            }

            byte[] gone = "HTTP/1.1 410 Gone\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
            await stream.WriteAsync(gone, ct);
        });

        using var proxy = new LocalMediaHeaderProxy();
        using LocalMediaHeaderProxy.ProxyStreamLease lease = proxy.Register(
            new Uri(upstream.BaseUri, "/videoplayback?id=audio140"),
            fileExtension: "m4a",
            isLiveSegmentStream: true);

        using var client = new HttpClient();
        using HttpResponseMessage resp = await client.GetAsync(lease.LocalUri, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("audio/mp4", resp.Content.Headers.ContentType?.MediaType);

        byte[] output = await resp.Content.ReadAsByteArrayAsync();

        // Starts with ftyp, moov appears once, emsg stripped, two moof boxes with sequence 1 & 2 and rebased tfdt
        Assert.Equal(0, output.AsSpan().IndexOf("ftyp"u8) - 4);
        int firstMoov = output.AsSpan().IndexOf("moov"u8);
        Assert.True(firstMoov > 0);
        Assert.Equal(-1, output.AsSpan(firstMoov + 4).IndexOf("moov"u8));
        Assert.Equal(-1, output.AsSpan().IndexOf("emsg"u8));

        int firstTfdt = output.AsSpan().IndexOf("tfdt"u8);
        Assert.True(firstTfdt > 0);
        Assert.Equal(0UL, ReadTfdtV1(output.AsSpan(firstTfdt - 4)));

        int secondTfdtOffset = output.AsSpan(firstTfdt + 4).IndexOf("tfdt"u8);
        Assert.True(secondTfdtOffset > 0);
        int secondTfdt = firstTfdt + 4 + secondTfdtOffset;
        Assert.Equal(221_184UL, ReadTfdtV1(output.AsSpan(secondTfdt - 4)));

        int firstMfhd = output.AsSpan().IndexOf("mfhd"u8);
        Assert.Equal(1u, ReadBigEndianUInt32(output.AsSpan(firstMfhd + 8)));
        int secondMfhd = firstMfhd + 4 + output.AsSpan(firstMfhd + 4).IndexOf("mfhd"u8);
        Assert.Equal(2u, ReadBigEndianUInt32(output.AsSpan(secondMfhd + 8)));
    }

    private static uint ReadBigEndianUInt32(ReadOnlySpan<byte> span) =>
        ((uint)span[0] << 24) | ((uint)span[1] << 16) | ((uint)span[2] << 8) | span[3];

    private static ulong ReadTfdtV1(ReadOnlySpan<byte> tfdtBox)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++)
        {
            v = (v << 8) | tfdtBox[12 + i];
        }
        return v;
    }

    private static byte[] BuildTestMp4AudioSegment(ulong baseDecodeTime, uint seqNum, byte[] payload)
    {
        static byte[] Box(string fourCc, params byte[][] parts)
        {
            int bodyLen = 0;
            foreach (byte[] p in parts) bodyLen += p.Length;
            byte[] buf = new byte[8 + bodyLen];
            uint total = (uint)buf.Length;
            buf[0] = (byte)(total >> 24);
            buf[1] = (byte)(total >> 16);
            buf[2] = (byte)(total >> 8);
            buf[3] = (byte)total;
            Encoding.ASCII.GetBytes(fourCc, buf.AsSpan(4, 4));
            int off = 8;
            foreach (byte[] p in parts)
            {
                Buffer.BlockCopy(p, 0, buf, off, p.Length);
                off += p.Length;
            }
            return buf;
        }

        byte[] ftyp = Box("ftyp", Encoding.ASCII.GetBytes("iso5\0\0\0\x01iso6"));

        byte[] mdhdBody = new byte[24];
        mdhdBody[12] = 0; mdhdBody[13] = 0; mdhdBody[14] = 0xAC; mdhdBody[15] = 0x44; // timescale 44100
        byte[] moov = Box("moov", Box("trak", Box("mdia", Box("mdhd", mdhdBody))));
        byte[] emsg = Box("emsg", new byte[12]);

        byte[] mfhdBody = new byte[8];
        mfhdBody[4] = (byte)(seqNum >> 24);
        mfhdBody[5] = (byte)(seqNum >> 16);
        mfhdBody[6] = (byte)(seqNum >> 8);
        mfhdBody[7] = (byte)seqNum;

        byte[] tfdtBody = new byte[12];
        tfdtBody[0] = 1; // v1
        ulong t = baseDecodeTime;
        for (int i = 11; i >= 4; i--) { tfdtBody[i] = (byte)(t & 0xFF); t >>= 8; }

        byte[] moof = Box("moof", Box("mfhd", mfhdBody), Box("traf", Box("tfdt", tfdtBody)));
        byte[] mdat = Box("mdat", payload);

        using var ms = new MemoryStream();
        ms.Write(ftyp);
        ms.Write(moov);
        ms.Write(emsg);
        ms.Write(moof);
        ms.Write(mdat);
        return ms.ToArray();
    }
}
