using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

/// <summary>
/// Stitches sequential YouTube live WebM (&amp;sq=N video) and fMP4 (&amp;sq=N audio) segments into continuous
/// HTTP byte streams for Windows Media Foundation playback via <see cref="LocalMediaHeaderProxy"/>.
/// </summary>
internal static class LiveSegmentStitcher
{
    private const uint IdSegment = 0x18538067;
    private const uint IdSeekHead = 0x114D9B74;
    private const uint IdInfo = 0x1549A966;
    private const uint IdDuration = 0x4489;
    private const uint IdCluster = 0x1F43B675;
    private const uint IdTimecode = 0xE7;
    private const uint IdCues = 0x1C53BB6B;
    private const byte IdVoid = 0xEC;

    private const uint BoxFtyp = 0x66747970; // "ftyp"
    private const uint BoxMoov = 0x6D6F6F76; // "moov"
    private const uint BoxTrak = 0x7472616B; // "trak"
    private const uint BoxMdia = 0x6D646961; // "mdia"
    private const uint BoxMdhd = 0x6D646864; // "mdhd"
    private const uint BoxMoof = 0x6D6F6F66; // "moof"
    private const uint BoxMfhd = 0x6D666864; // "mfhd"
    private const uint BoxTraf = 0x74726166; // "traf"
    private const uint BoxTfdt = 0x74666474; // "tfdt"
    private const uint BoxMdat = 0x6D646174; // "mdat"

    private const int MaxEdgeRetries = 16;
    private const int RetryDelayMs = 500;
    private const int DvrResyncThresholdRetries = 6;
    private const long DefaultWebmStepMs = 5_000;
    private const long MaxWebmStepMs = 20_000;
    private const long DefaultAudioTimescale = 44_100;

    private static readonly byte[] LiveWebmHeaders = BuildLiveHeaders("video/webm");
    private static readonly byte[] LiveMp4AudioHeaders = BuildLiveHeaders("audio/mp4");

    internal sealed class LiveSequenceAnchor
    {
        private readonly Lock _lock = new();
        private readonly TaskCompletionSource<long> _startSeqTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long? _startSeq;
        private long _currentVideoSeq = -1;

        public void PublishVideoHead(long startSeq)
        {
            lock (_lock)
            {
                _startSeq ??= startSeq;
                if (startSeq > _currentVideoSeq)
                {
                    _currentVideoSeq = startSeq;
                }
            }
            _startSeqTcs.TrySetResult(startSeq);
        }

        public void UpdateVideoSeq(long seq)
        {
            lock (_lock)
            {
                if (seq > _currentVideoSeq)
                {
                    _currentVideoSeq = seq;
                }
            }
        }

        public async Task<long?> TryGetAudioStartSeqAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                if (_currentVideoSeq >= 0)
                {
                    return _currentVideoSeq;
                }
                if (_startSeq.HasValue)
                {
                    return _startSeq.Value;
                }
            }

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(2));
                return await _startSeqTcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    private struct TimecodeRebaser(long defaultStep, long maxNormalStep)
    {
        private long? _base;
        private long? _lastRaw;
        private long _lastEmitted;
        private long _lastStep = defaultStep;

        public long DefaultStep
        {
            get => _lastStep;
            set
            {
                if (value > 0)
                {
                    _lastStep = value;
                }
            }
        }

        public long MaxNormalStep { get; set; } = maxNormalStep;

        public long Rebase(long raw)
        {
            if (!_base.HasValue || !_lastRaw.HasValue)
            {
                _base = raw;
                _lastRaw = raw;
                _lastEmitted = 0;
                return 0;
            }

            long delta = raw - _lastRaw.Value;
            if (delta < 0 || delta > MaxNormalStep)
            {
                long next = _lastEmitted + _lastStep;
                _base = raw - next;
                _lastRaw = raw;
                _lastEmitted = next;
                return next;
            }

            if (delta > 0)
            {
                _lastStep = delta;
            }

            long emitted = raw - _base.Value;
            _lastRaw = raw;
            _lastEmitted = emitted;
            return emitted;
        }
    }

    private static byte[] BuildLiveHeaders(string contentType) => Encoding.Latin1.GetBytes(
        $"HTTP/1.1 200 OK\r\n" +
        $"Content-Type: {contentType}\r\n" +
        $"Accept-Ranges: none\r\n" +
        $"Cache-Control: no-store\r\n" +
        $"Connection: close\r\n\r\n");

    internal static async Task RelayAsync(
        Func<Uri, HttpMethod, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> sendRequestAsync,
        Uri baseUri,
        bool isHead,
        bool isMp4Audio,
        LiveSequenceAnchor? anchor,
        Stream clientStream,
        Action? onHeadersSent,
        CancellationToken ct,
        bool writeHttpHeaders = true)
    {
        if (writeHttpHeaders)
        {
            await clientStream.WriteAsync(isMp4Audio ? LiveMp4AudioHeaders : LiveWebmHeaders, ct).ConfigureAwait(false);
            onHeadersSent?.Invoke();
            if (isHead)
            {
                await clientStream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }
        }

        (long nextSeq, byte[]? initialSegment) = await BootstrapStartAsync(sendRequestAsync, baseUri, isMp4Audio, anchor, ct).ConfigureAwait(false);

        var rebaser = new TimecodeRebaser(
            isMp4Audio ? DefaultAudioTimescale * 5 : DefaultWebmStepMs,
            isMp4Audio ? DefaultAudioTimescale * 20 : MaxWebmStepMs);
        uint mp4SeqNumber = 0;

        if (initialSegment is not null)
        {
            ReadOnlyMemory<byte> initialPayload = isMp4Audio
                ? BuildFirstMp4Segment(initialSegment, ref rebaser, ref mp4SeqNumber)
                : PatchFirstWebmSegment(initialSegment, ref rebaser);

            if (!initialPayload.IsEmpty)
            {
                await clientStream.WriteAsync(initialPayload, ct).ConfigureAwait(false);
                await clientStream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (nextSeq < 0)
            {
                return;
            }
        }

        bool isFirst = initialSegment is null;
        long currentSeq = nextSeq;
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<(long Seq, byte[]? Bytes)>? prefetchTask = null;

        try
        {
            prefetchTask = FetchSegmentWithRecoveryAsync(sendRequestAsync, baseUri, currentSeq, loopCts.Token);

            while (!loopCts.IsCancellationRequested)
            {
                (long fetchedSeq, byte[]? segmentBytes) = await prefetchTask.ConfigureAwait(false);
                prefetchTask = null;
                if (segmentBytes is null || segmentBytes.Length == 0)
                {
                    break;
                }

                if (!isMp4Audio)
                {
                    anchor?.UpdateVideoSeq(fetchedSeq);
                }

                currentSeq = fetchedSeq + 1;
                prefetchTask = FetchSegmentWithRecoveryAsync(sendRequestAsync, baseUri, currentSeq, loopCts.Token);

                ReadOnlyMemory<byte> payload;
                if (isMp4Audio)
                {
                    payload = isFirst
                        ? BuildFirstMp4Segment(segmentBytes, ref rebaser, ref mp4SeqNumber)
                        : BuildSubsequentMp4Segment(segmentBytes, ref rebaser, ref mp4SeqNumber);
                    isFirst = false;
                }
                else if (isFirst)
                {
                    payload = PatchFirstWebmSegment(segmentBytes, ref rebaser);
                    isFirst = false;
                }
                else if (TryExtractSubsequentWebmClusters(segmentBytes, ref rebaser, out int clusterOffset, out int clusterLength))
                {
                    payload = segmentBytes.AsMemory(clusterOffset, clusterLength);
                }
                else
                {
                    continue;
                }

                if (payload.IsEmpty)
                {
                    continue;
                }

                await clientStream.WriteAsync(payload, loopCts.Token).ConfigureAwait(false);
                await clientStream.FlushAsync(loopCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            Safe.TryIgnore(loopCts.Cancel, "LiveSegmentStitcher.CancelPrefetch");
            if (prefetchTask is not null)
            {
                try
                {
                    await prefetchTask.ConfigureAwait(false);
                }
                catch
                {
                    // Observe cancelled/failed prefetch cleanly when client disconnects.
                }
            }
        }
    }

    private static async Task<(long NextSeq, byte[]? InitialSegment)> BootstrapStartAsync(
        Func<Uri, HttpMethod, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> sendRequestAsync,
        Uri baseUri,
        bool isMp4Audio,
        LiveSequenceAnchor? anchor,
        CancellationToken ct)
    {
        if (isMp4Audio && anchor is not null)
        {
            long? syncedSeq = await anchor.TryGetAudioStartSeqAsync(ct).ConfigureAwait(false);
            if (syncedSeq.HasValue)
            {
                return (syncedSeq.Value, null);
            }
        }

        using HttpResponseMessage headResp = await sendRequestAsync(baseUri, HttpMethod.Head, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (headResp.IsSuccessStatusCode && TryReadHeadSequence(headResp, out long headSeq))
        {
            long startSeq = headSeq >= 2 ? headSeq - 2 : headSeq;
            if (!isMp4Audio)
            {
                anchor?.PublishVideoHead(startSeq);
            }
            return (startSeq, null);
        }

        using HttpResponseMessage getResp = await sendRequestAsync(baseUri, HttpMethod.Get, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        getResp.EnsureSuccessStatusCode();

        if (TryReadHeadSequence(getResp, out long getHeadSeq))
        {
            if (getHeadSeq >= 2)
            {
                long startSeq = getHeadSeq - 2;
                if (!isMp4Audio)
                {
                    anchor?.PublishVideoHead(startSeq);
                }
                return (startSeq, null);
            }

            if (!isMp4Audio)
            {
                anchor?.PublishVideoHead(getHeadSeq);
            }
            byte[] bytes = await getResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return (getHeadSeq + 1, bytes);
        }

        byte[] fallbackBytes = await getResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return (-1, fallbackBytes);
    }

    private static async Task<(long Seq, byte[]? Bytes)> FetchSegmentWithRecoveryAsync(
        Func<Uri, HttpMethod, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> sendRequestAsync,
        Uri baseUri,
        long seq,
        CancellationToken ct)
    {
        long targetSeq = seq;
        for (int attempt = 0; attempt < MaxEdgeRetries && !ct.IsCancellationRequested; attempt++)
        {
            Uri segUri = BuildSequenceUri(baseUri, targetSeq);
            using HttpResponseMessage resp = await sendRequestAsync(segUri, HttpMethod.Get, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NoContent)
            {
                byte[] data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (data.Length > 0)
                {
                    return (targetSeq, data);
                }
            }
            else if (resp.StatusCode != HttpStatusCode.NotFound &&
                     resp.StatusCode != HttpStatusCode.NoContent &&
                     resp.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                resp.EnsureSuccessStatusCode();
            }

            if (attempt >= DvrResyncThresholdRetries && resp.StatusCode == HttpStatusCode.NotFound)
            {
                using HttpResponseMessage probe = await sendRequestAsync(baseUri, HttpMethod.Head, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (probe.IsSuccessStatusCode && TryReadHeadSequence(probe, out long headSeq) && headSeq > targetSeq + 4)
                {
                    targetSeq = Math.Max(0, headSeq - 2);
                    continue;
                }
            }

            await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
        }

        return (targetSeq, null);
    }

    internal static Uri BuildSequenceUri(Uri baseUri, long seq)
    {
        string raw = baseUri.AbsoluteUri;
        string query = baseUri.Query;
        if (!string.IsNullOrEmpty(query))
        {
            int sqIdx = query.IndexOf("?sq=", StringComparison.OrdinalIgnoreCase);
            if (sqIdx < 0)
            {
                sqIdx = query.IndexOf("&sq=", StringComparison.OrdinalIgnoreCase);
            }

            if (sqIdx >= 0)
            {
                int rawSqStart = raw.Length - query.Length + sqIdx + 4;
                int ampIdx = raw.IndexOf('&', rawSqStart);
                string replaced = ampIdx >= 0
                    ? string.Concat(raw.AsSpan(0, rawSqStart), seq.ToString(CultureInfo.InvariantCulture), raw.AsSpan(ampIdx))
                    : string.Concat(raw.AsSpan(0, rawSqStart), seq.ToString(CultureInfo.InvariantCulture));
                return new Uri(replaced, UriKind.Absolute);
            }
        }

        string sep = string.IsNullOrEmpty(query) ? "?" : "&";
        return new Uri($"{raw}{sep}sq={seq.ToString(CultureInfo.InvariantCulture)}", UriKind.Absolute);
    }

    internal static bool TryReadHeadSequence(HttpResponseMessage response, out long headSeq)
    {
        headSeq = 0;
        if (!response.Headers.TryGetValues("X-Head-Seqnum", out IEnumerable<string>? values))
        {
            return false;
        }

        foreach (string val in values)
        {
            if (long.TryParse(val.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed >= 0)
            {
                headSeq = parsed;
                return true;
            }
        }

        return false;
    }

    // ── WebM EBML Patching ───────────────────────────────────────────────────

    private static ReadOnlyMemory<byte> PatchFirstWebmSegment(byte[] buffer, ref TimecodeRebaser rebaser)
    {
        Span<byte> span = buffer.AsSpan();
        if (!TryFindWebmSegment(span, out int segDataOffset, out int segEnd, out bool segUnknown, out int sizeOffset, out int sizeLen))
        {
            return buffer;
        }

        if (!segUnknown)
        {
            WriteUnknownVintSize(span.Slice(sizeOffset, sizeLen));
        }

        int pos = segDataOffset;
        int validEnd = segEnd;
        while (pos < segEnd && TryReadElementHeader(span, pos, out uint id, out long size, out bool unknownSize, out _, out _, out int dataOffset))
        {
            if (id == IdCluster)
            {
                int clusterEnd = (!unknownSize && size >= 0 && dataOffset + size <= segEnd)
                    ? dataOffset + (int)size
                    : segEnd;
                RebaseWebmClusterTimecode(span, dataOffset, clusterEnd, ref rebaser);
                validEnd = clusterEnd;
                if (unknownSize || size < 0)
                {
                    return buffer.AsMemory(0, validEnd);
                }

                pos = clusterEnd;
                continue;
            }

            if (unknownSize || size < 0 || dataOffset + size > segEnd)
            {
                break;
            }

            int elemEnd = dataOffset + (int)size;
            if (id is IdSeekHead or IdCues)
            {
                OverwriteWithVoid(span[pos..elemEnd]);
            }
            else if (id == IdInfo)
            {
                StripDurationFromInfo(span, dataOffset, elemEnd);
            }

            pos = elemEnd;
        }

        return buffer.AsMemory(0, validEnd);
    }

    private static bool TryExtractSubsequentWebmClusters(
        byte[] buffer,
        ref TimecodeRebaser rebaser,
        out int clusterOffset,
        out int clusterLength)
    {
        clusterOffset = -1;
        clusterLength = 0;
        Span<byte> span = buffer.AsSpan();
        if (!TryFindWebmSegment(span, out int segDataOffset, out int segEnd, out _, out _, out _))
        {
            return false;
        }

        int pos = segDataOffset;
        int lastClusterEnd = -1;
        while (pos < segEnd && TryReadElementHeader(span, pos, out uint id, out long size, out bool unknownSize, out _, out _, out int dataOffset))
        {
            if (id == IdCluster)
            {
                if (clusterOffset < 0)
                {
                    clusterOffset = pos;
                }

                int clusterEnd = (!unknownSize && size >= 0 && dataOffset + size <= segEnd)
                    ? dataOffset + (int)size
                    : segEnd;
                RebaseWebmClusterTimecode(span, dataOffset, clusterEnd, ref rebaser);
                lastClusterEnd = clusterEnd;
                if (unknownSize || size < 0)
                {
                    break;
                }

                pos = clusterEnd;
                continue;
            }

            if (unknownSize || size < 0 || dataOffset + size > segEnd)
            {
                break;
            }

            pos = dataOffset + (int)size;
        }

        if (clusterOffset < 0 || lastClusterEnd <= clusterOffset)
        {
            return false;
        }

        clusterLength = lastClusterEnd - clusterOffset;
        return true;
    }

    private static bool TryFindWebmSegment(
        ReadOnlySpan<byte> span,
        out int segDataOffset,
        out int segEnd,
        out bool segUnknown,
        out int sizeOffset,
        out int sizeLen)
    {
        segDataOffset = 0;
        segEnd = 0;
        segUnknown = false;
        sizeOffset = 0;
        sizeLen = 0;

        int pos = 0;
        while (pos < span.Length && TryReadElementHeader(span, pos, out uint id, out long size, out bool unknown, out int sOff, out int sLen, out int dataOffset))
        {
            if (id == IdSegment)
            {
                segDataOffset = dataOffset;
                segUnknown = unknown;
                sizeOffset = sOff;
                sizeLen = sLen;
                segEnd = (!unknown && size >= 0 && dataOffset + size <= span.Length)
                    ? dataOffset + (int)size
                    : span.Length;
                return true;
            }

            if (unknown || size < 0 || dataOffset + size > span.Length)
            {
                return false;
            }

            pos = dataOffset + (int)size;
        }

        return false;
    }

    private static void StripDurationFromInfo(Span<byte> span, int start, int end)
    {
        int pos = start;
        while (pos < end && TryReadElementHeader(span, pos, out uint id, out long size, out bool unknownSize, out _, out _, out int dataOffset))
        {
            if (unknownSize || size < 0 || dataOffset + size > end)
            {
                return;
            }

            int elemEnd = dataOffset + (int)size;
            if (id == IdDuration)
            {
                OverwriteWithVoid(span[pos..elemEnd]);
            }

            pos = elemEnd;
        }
    }

    private static void RebaseWebmClusterTimecode(Span<byte> span, int clusterDataStart, int clusterEnd, ref TimecodeRebaser rebaser)
    {
        int pos = clusterDataStart;
        for (int i = 0; i < 8 && pos < clusterEnd; i++)
        {
            if (!TryReadElementHeader(span, pos, out uint id, out long size, out bool unknownSize, out _, out _, out int dataOffset))
            {
                return;
            }

            if (id == IdTimecode && !unknownSize && size is > 0 and <= 8 && dataOffset + size <= clusterEnd)
            {
                Span<byte> tcSpan = span.Slice(dataOffset, (int)size);
                long raw = ReadUnsignedBigEndian(tcSpan);
                long rebased = rebaser.Rebase(raw);
                WriteUnsignedBigEndian(tcSpan, rebased);
                return;
            }

            if (unknownSize || size < 0 || dataOffset + size > clusterEnd)
            {
                return;
            }

            pos = dataOffset + (int)size;
        }
    }

    private static void OverwriteWithVoid(Span<byte> target)
    {
        if (target.Length < 2)
        {
            return;
        }

        int payloadCapacity1 = target.Length - 2;
        int vintLen = payloadCapacity1 <= 126 ? 1 : (target.Length - 3 <= 16382 ? 2 : 4);
        int payloadLen = target.Length - 1 - vintLen;
        if (payloadLen < 0)
        {
            return;
        }

        target[0] = IdVoid;
        WriteVintSize(target.Slice(1, vintLen), payloadLen);
        target[(1 + vintLen)..].Clear();
    }

    private static bool TryReadElementHeader(
        ReadOnlySpan<byte> span,
        int offset,
        out uint id,
        out long size,
        out bool unknownSize,
        out int sizeOffset,
        out int sizeLen,
        out int dataOffset)
    {
        id = 0;
        size = 0;
        unknownSize = false;
        sizeOffset = 0;
        sizeLen = 0;
        dataOffset = 0;

        if (!TryReadVint(span, offset, maskMarker: false, out long rawId, out int idLen, out _))
        {
            return false;
        }

        sizeOffset = offset + idLen;
        if (!TryReadVint(span, sizeOffset, maskMarker: true, out size, out sizeLen, out unknownSize))
        {
            return false;
        }

        id = (uint)rawId;
        dataOffset = sizeOffset + sizeLen;
        return dataOffset <= span.Length;
    }

    private static bool TryReadVint(
        ReadOnlySpan<byte> span,
        int offset,
        bool maskMarker,
        out long value,
        out int length,
        out bool isUnknown)
    {
        value = 0;
        length = 0;
        isUnknown = false;
        if (offset < 0 || offset >= span.Length)
        {
            return false;
        }

        byte first = span[offset];
        if (first == 0)
        {
            return false;
        }

        int len = 1;
        while (len <= 8 && (first & (0x80 >> (len - 1))) == 0)
        {
            len++;
        }

        if (len > 8 || offset + len > span.Length)
        {
            return false;
        }

        long acc = maskMarker ? first & ((1 << (8 - len)) - 1) : first;
        for (int i = 1; i < len; i++)
        {
            acc = (acc << 8) | span[offset + i];
        }

        if (maskMarker)
        {
            long allOnes = len == 8 ? 0x00FFFFFFFFFFFFFFL : (1L << (7 * len)) - 1;
            if (acc == allOnes)
            {
                isUnknown = true;
                acc = -1;
            }
        }

        value = acc;
        length = len;
        return true;
    }

    private static void WriteUnknownVintSize(Span<byte> sizeSpan)
    {
        int len = sizeSpan.Length;
        sizeSpan[0] = (byte)(0x80 >> (len - 1) | ((1 << (8 - len)) - 1));
        for (int i = 1; i < len; i++)
        {
            sizeSpan[i] = 0xFF;
        }
    }

    private static void WriteVintSize(Span<byte> dest, long value)
    {
        int len = dest.Length;
        long v = value;
        for (int i = len - 1; i >= 0; i--)
        {
            dest[i] = (byte)(v & 0xFF);
            v >>= 8;
        }

        dest[0] |= (byte)(0x80 >> (len - 1));
    }

    // ── ISO-BMFF (fMP4 Audio) Patching ───────────────────────────────────────

    private static ReadOnlyMemory<byte> BuildFirstMp4Segment(byte[] buffer, ref TimecodeRebaser rebaser, ref uint seqNumber)
    {
        if (TryExtractMp4Timescale(buffer, out uint timescale) && timescale > 0)
        {
            rebaser.DefaultStep = timescale * 5L;
            rebaser.MaxNormalStep = timescale * 20L;
        }

        return BuildMp4Output(buffer, includeInitBoxes: true, ref rebaser, ref seqNumber);
    }

    private static ReadOnlyMemory<byte> BuildSubsequentMp4Segment(byte[] buffer, ref TimecodeRebaser rebaser, ref uint seqNumber) =>
        BuildMp4Output(buffer, includeInitBoxes: false, ref rebaser, ref seqNumber);

    private static byte[] BuildMp4Output(byte[] buffer, bool includeInitBoxes, ref TimecodeRebaser rebaser, ref uint seqNumber)
    {
        Span<byte> span = buffer.AsSpan();
        using var ms = new MemoryStream(buffer.Length);
        int pos = 0;
        while (TryReadMp4Box(span, pos, span.Length, out uint type, out int headerLen, out int boxEnd))
        {
            if (includeInitBoxes && (type == BoxFtyp || type == BoxMoov))
            {
                ms.Write(span[pos..boxEnd]);
            }
            else if (type == BoxMoof)
            {
                seqNumber++;
                PatchMoofBox(span.Slice(pos + headerLen, boxEnd - pos - headerLen), seqNumber, ref rebaser);
                ms.Write(span[pos..boxEnd]);
            }
            else if (type == BoxMdat)
            {
                ms.Write(span[pos..boxEnd]);
            }

            pos = boxEnd;
        }

        return ms.ToArray();
    }

    private static bool TryExtractMp4Timescale(ReadOnlySpan<byte> span, out uint timescale)
    {
        timescale = 0;
        int pos = 0;
        while (TryReadMp4Box(span, pos, span.Length, out uint type, out int headerLen, out int boxEnd))
        {
            if (type == BoxMoov)
            {
                return TryFindMdhdTimescale(span, pos + headerLen, boxEnd, out timescale);
            }
            pos = boxEnd;
        }
        return false;
    }

    private static bool TryFindMdhdTimescale(ReadOnlySpan<byte> span, int start, int end, out uint timescale)
    {
        timescale = 0;
        int pos = start;
        while (TryReadMp4Box(span, pos, end, out uint type, out int headerLen, out int boxEnd))
        {
            int payloadStart = pos + headerLen;
            if (type == BoxMdhd)
            {
                if (boxEnd - payloadStart < 24) return false;
                byte version = span[payloadStart];
                int tsOffset = version == 1 ? payloadStart + 20 : payloadStart + 12;
                if (tsOffset + 4 > boxEnd) return false;
                timescale = (uint)ReadUnsignedBigEndian(span.Slice(tsOffset, 4));
                return timescale > 0;
            }

            if ((type == BoxTrak || type == BoxMdia) && TryFindMdhdTimescale(span, payloadStart, boxEnd, out timescale))
            {
                return true;
            }

            pos = boxEnd;
        }
        return false;
    }

    private static void PatchMoofBox(Span<byte> moofPayload, uint sequenceNumber, ref TimecodeRebaser rebaser)
    {
        int pos = 0;
        while (TryReadMp4Box(moofPayload, pos, moofPayload.Length, out uint type, out int headerLen, out int boxEnd))
        {
            int payloadStart = pos + headerLen;
            if (type == BoxMfhd && boxEnd - payloadStart >= 8)
            {
                WriteUnsignedBigEndian(moofPayload.Slice(payloadStart + 4, 4), sequenceNumber);
            }
            else if (type == BoxTraf)
            {
                PatchTrafBox(moofPayload[payloadStart..boxEnd], ref rebaser);
            }

            pos = boxEnd;
        }
    }

    private static void PatchTrafBox(Span<byte> trafPayload, ref TimecodeRebaser rebaser)
    {
        int pos = 0;
        while (TryReadMp4Box(trafPayload, pos, trafPayload.Length, out uint type, out int headerLen, out int boxEnd))
        {
            int payloadStart = pos + headerLen;
            if (type == BoxTfdt && boxEnd - payloadStart >= 8)
            {
                byte version = trafPayload[payloadStart];
                if (version == 1 && boxEnd - payloadStart >= 12)
                {
                    Span<byte> dtSpan = trafPayload.Slice(payloadStart + 4, 8);
                    long raw = ReadUnsignedBigEndian(dtSpan);
                    long rebased = rebaser.Rebase(raw);
                    WriteUnsignedBigEndian(dtSpan, rebased);
                }
                else if (version == 0 && boxEnd - payloadStart >= 8)
                {
                    Span<byte> dtSpan = trafPayload.Slice(payloadStart + 4, 4);
                    long raw = ReadUnsignedBigEndian(dtSpan);
                    long rebased = rebaser.Rebase(raw);
                    WriteUnsignedBigEndian(dtSpan, rebased);
                }
                return;
            }

            pos = boxEnd;
        }
    }

    private static bool TryReadMp4Box(ReadOnlySpan<byte> span, int offset, int limit, out uint type, out int headerLen, out int boxEnd)
    {
        type = 0;
        headerLen = 0;
        boxEnd = 0;
        if (offset < 0 || offset + 8 > limit || limit > span.Length)
        {
            return false;
        }

        long size = ReadUnsignedBigEndian(span.Slice(offset, 4));
        type = (uint)ReadUnsignedBigEndian(span.Slice(offset + 4, 4));
        headerLen = 8;
        if (size == 1)
        {
            if (offset + 16 > limit)
            {
                return false;
            }
            size = ReadUnsignedBigEndian(span.Slice(offset + 8, 8));
            headerLen = 16;
        }
        else if (size == 0)
        {
            size = limit - offset;
        }

        if (size < headerLen || offset + size > limit)
        {
            return false;
        }

        boxEnd = offset + (int)size;
        return true;
    }

    private static long ReadUnsignedBigEndian(ReadOnlySpan<byte> bytes)
    {
        long acc = 0;
        foreach (byte b in bytes)
        {
            acc = (acc << 8) | b;
        }
        return acc;
    }

    private static void WriteUnsignedBigEndian(Span<byte> dest, long value)
    {
        long v = value;
        for (int i = dest.Length - 1; i >= 0; i--)
        {
            dest[i] = (byte)(v & 0xFF);
            v >>= 8;
        }
    }
}
