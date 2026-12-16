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
}
