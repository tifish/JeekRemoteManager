using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace JeekRemoteManager.Services;

public enum ZmodemTransferDirection
{
    Download,
    Upload,
}

public sealed record ZmodemTransferResult(IReadOnlyList<string> Files);

public sealed class ZmodemTransferCanceledException : Exception
{
    public ZmodemTransferCanceledException(string message) : base(message)
    {
    }
}

public sealed record ZmodemDetection(
    ZmodemTransferDirection Direction,
    byte[] DisplayBytes,
    byte[] ProtocolBytes);

/// <summary>
/// Watches the terminal byte stream for the header a remote <c>sz</c>/<c>rz</c> emits.
/// This sits on the receive path of every 8-bit-clean channel, so it has to stay cheap:
/// the patterns are hoisted into static arrays (passed as <c>params</c> they allocated
/// six arrays per scanned byte) and the scan hops between ZPAD bytes instead of trying
/// every pattern at every offset.
/// </summary>
public sealed class ZmodemTriggerDetector
{
    // The longest trigger is 6 bytes, so up to the last 5 bytes of a packet can still be
    // the start of one. Holding back that many unconditionally cost every SSH terminal
    // real latency: a single echoed keystroke is one byte, so nothing was displayed until
    // the flush timer fired ~80 ms later. Only a tail that is genuinely the beginning of
    // a trigger is withheld now, and every trigger starts with ZPAD — so ordinary output,
    // which is the overwhelming majority, passes straight through.
    private const int MaxRetainedBytes = 5;

    private static readonly byte[] HexDownloadTrigger =
    [
        ZmodemConstants.ZPAD, ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZHEX, (byte)'0', (byte)'0',
    ];

    private static readonly byte[] HexUploadTrigger =
    [
        ZmodemConstants.ZPAD, ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZHEX, (byte)'0', (byte)'1',
    ];

    private static readonly byte[] BinDownloadTrigger =
        [ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZBIN, (byte)ZmodemHeaderType.ZRQINIT];

    private static readonly byte[] Bin32DownloadTrigger =
        [ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZBIN32, (byte)ZmodemHeaderType.ZRQINIT];

    private static readonly byte[] BinUploadTrigger =
        [ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZBIN, (byte)ZmodemHeaderType.ZRINIT];

    private static readonly byte[] Bin32UploadTrigger =
        [ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZBIN32, (byte)ZmodemHeaderType.ZRINIT];

    // Reused across packets: it settles at the largest packet size seen and then stops
    // growing, so a steady stream allocates only when a partial trigger is split across reads.
    private const int MaxRetainedPendingCapacity = 64 * 1024;
    private byte[] _pending = [];
    private int _pendingLength;

    /// <summary>
    /// Zero-copy fast path for callers that already hold a byte array and treat
    /// <paramref name="displayBytes"/> as read-only: when nothing is pending and the packet
    /// neither contains nor ends with a trigger prefix, <paramref name="data"/> is handed
    /// straight back without allocating a copy.
    /// </summary>
    public ZmodemDetection? Append(byte[] data, out byte[] displayBytes)
    {
        displayBytes = [];
        if (data.Length == 0)
            return null;

        if (_pendingLength == 0)
        {
            var span = data.AsSpan();
            if (FindTrigger(span) is { } directTrigger)
            {
                var (index, direction) = directTrigger;
                return new ZmodemDetection(direction, span[..index].ToArray(), span[index..].ToArray());
            }

            var directRetain = PartialTriggerTailLength(span);
            if (directRetain == 0)
            {
                displayBytes = data;
                return null;
            }

            if (directRetain == data.Length)
            {
                AppendPending(span);
                return null;
            }

            var directFlush = data.Length - directRetain;
            displayBytes = span[..directFlush].ToArray();
            AppendPending(span[directFlush..]);
            return null;
        }

        return Append(data.AsSpan(), out displayBytes);
    }

    public ZmodemDetection? Append(ReadOnlySpan<byte> data, out byte[] displayBytes)
    {
        displayBytes = [];
        if (data.Length == 0)
            return null;

        // Fast path: nothing pending from the previous packet — scan data directly
        // so normal SSH packets are copied at most once instead of twice.
        if (_pendingLength == 0)
        {
            if (FindTrigger(data) is { } directTrigger)
            {
                var (index, direction) = directTrigger;
                return new ZmodemDetection(direction, data[..index].ToArray(), data[index..].ToArray());
            }

            var directRetain = PartialTriggerTailLength(data);
            if (directRetain == data.Length)
            {
                AppendPending(data);
                return null;
            }

            var directFlush = data.Length - directRetain;
            displayBytes = data[..directFlush].ToArray();
            if (directRetain > 0)
                AppendPending(data[directFlush..]);
            return null;
        }

        AppendPending(data);
        var pending = _pending.AsSpan(0, _pendingLength);

        if (FindTrigger(pending) is { } trigger)
        {
            var (index, direction) = trigger;
            var prefix = pending[..index].ToArray();
            var protocol = pending[index..].ToArray();
            _pendingLength = 0;
            return new ZmodemDetection(direction, prefix, protocol);
        }

        var retain = PartialTriggerTailLength(pending);
        if (retain == _pendingLength)
            return null;

        var flushCount = _pendingLength - retain;
        displayBytes = pending[..flushCount].ToArray();
        // Overlapping move; Span.CopyTo has memmove semantics.
        pending[flushCount..].CopyTo(_pending);
        _pendingLength = retain;
        return null;
    }

    /// <summary>
    /// How many trailing bytes could still turn into a trigger once more data arrives.
    /// A trigger starts with ZPAD, so this is the length of the longest suffix that is a
    /// proper prefix of one — normally zero, which lets the whole packet render at once.
    /// </summary>
    private static int PartialTriggerTailLength(ReadOnlySpan<byte> pending)
    {
        var maxTail = Math.Min(MaxRetainedBytes, pending.Length);
        for (var length = maxTail; length > 0; length--)
        {
            var tail = pending[^length..];
            if (tail[0] != ZmodemConstants.ZPAD)
                continue;
            if (IsTriggerPrefix(tail))
                return length;
        }

        return 0;
    }

    private static bool IsTriggerPrefix(ReadOnlySpan<byte> candidate) =>
        StartsWith(HexDownloadTrigger, candidate)
        || StartsWith(HexUploadTrigger, candidate)
        || StartsWith(BinDownloadTrigger, candidate)
        || StartsWith(Bin32DownloadTrigger, candidate)
        || StartsWith(BinUploadTrigger, candidate)
        || StartsWith(Bin32UploadTrigger, candidate);

    /// <summary>True when <paramref name="candidate"/> is a prefix of <paramref name="trigger"/>.</summary>
    private static bool StartsWith(ReadOnlySpan<byte> trigger, ReadOnlySpan<byte> candidate) =>
        candidate.Length <= trigger.Length && trigger[..candidate.Length].SequenceEqual(candidate);

    /// <summary>True while a partial trigger is being held back and still needs flushing.</summary>
    public bool HasPendingBytes => _pendingLength > 0;

    public byte[] Flush()
    {
        if (_pendingLength == 0)
        {
            if (_pending.Length > MaxRetainedPendingCapacity)
                _pending = [];
            return [];
        }

        var bytes = _pending.AsSpan(0, _pendingLength).ToArray();
        _pendingLength = 0;
        if (_pending.Length > MaxRetainedPendingCapacity)
            _pending = [];
        return bytes;
    }

    private void AppendPending(ReadOnlySpan<byte> data)
    {
        var required = _pendingLength + data.Length;
        if (_pending.Length < required)
            Array.Resize(ref _pending, Math.Max(required, 8192));

        data.CopyTo(_pending.AsSpan(_pendingLength));
        _pendingLength = required;
    }

    private static (int Index, ZmodemTransferDirection Direction)? FindTrigger(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            // Every trigger starts with ZPAD, so ordinary shell output costs one
            // vectorized scan of the packet instead of a per-byte comparison chain.
            var found = bytes[offset..].IndexOf(ZmodemConstants.ZPAD);
            if (found < 0)
                return null;

            var index = offset + found;
            var window = bytes[index..];
            if (window.StartsWith(HexDownloadTrigger))
                return (index, ZmodemTransferDirection.Download);
            if (window.StartsWith(HexUploadTrigger))
                return (index, ZmodemTransferDirection.Upload);
            if (window.StartsWith(BinDownloadTrigger) || window.StartsWith(Bin32DownloadTrigger))
                return (index, ZmodemTransferDirection.Download);
            if (window.StartsWith(BinUploadTrigger) || window.StartsWith(Bin32UploadTrigger))
                return (index, ZmodemTransferDirection.Upload);

            offset = index + 1;
        }

        return null;
    }
}

/// <summary>
/// Carries received bytes from the terminal's read thread to the ZMODEM state machine.
/// Packets are queued whole and handed out from the current one, so a transfer costs a
/// channel operation per packet rather than per byte, and the common read completes
/// synchronously without allocating a task.
/// </summary>
public sealed class ZmodemByteQueue
{
    private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    // Reader-side state only: the chunk being handed out and how far into it we are.
    private byte[] _current = [];
    private int _currentOffset;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return;

        _channel.Writer.TryWrite(bytes.ToArray());
    }

    public ValueTask<byte> ReadByteAsync(CancellationToken cancellationToken)
    {
        if (_currentOffset < _current.Length)
            return new ValueTask<byte>(_current[_currentOffset++]);

        return ReadFromNextChunkAsync(cancellationToken);
    }

    private async ValueTask<byte> ReadFromNextChunkAsync(CancellationToken cancellationToken)
    {
        while (_currentOffset >= _current.Length)
        {
            _current = await _channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            _currentOffset = 0;
        }

        return _current[_currentOffset++];
    }

    /// <summary>
    /// Takes back everything not yet consumed, so the terminal can display bytes the
    /// sender wrote after the protocol finished.
    ///
    /// Call only once the reader has stopped: <c>_current</c> belongs to the reader, and
    /// the caller must have stopped feeding <see cref="Append"/> as well — anything
    /// written after this returns is dropped, since nothing reads the queue afterwards.
    /// </summary>
    public byte[] DrainAvailable()
    {
        var remaining = new List<byte>();
        if (_currentOffset < _current.Length)
            remaining.AddRange(_current.AsSpan(_currentOffset));
        _current = [];
        _currentOffset = 0;

        while (_channel.Reader.TryRead(out var chunk))
            remaining.AddRange(chunk);

        return remaining.ToArray();
    }

    public void Complete(Exception? error = null)
    {
        if (error is null)
            _channel.Writer.TryComplete();
        else
            _channel.Writer.TryComplete(error);
    }
}

public sealed class ZmodemSession
{
    private readonly Func<byte[], CancellationToken, Task> _writeAsync;
    private readonly Func<CancellationToken, ValueTask<byte>> _readByteAsync;
    private readonly Action<string>? _trace;
    private readonly Queue<byte> _pushback = new();
    private byte[] _rxBuffer = new byte[8192];
    private readonly List<byte> _txSubpacketBuffer = new(8192 + 64);
    private ZmodemHeaderFormat _lastHeaderFormat = ZmodemHeaderFormat.Hex;
    private bool _peerSupportsCrc32 = true;

    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Ceiling on one data subpacket. The protocol tops out at 1024 bytes, and the
    /// common senders negotiate 8192; anything beyond that means the frame terminator
    /// was lost or the peer is not speaking ZMODEM at all. Without a bound the reader
    /// accumulates whatever arrives until the process runs out of memory, so cap it
    /// generously and fail the frame instead.
    /// </summary>
    public const int MaxDataSubpacketBytes = 64 * 1024;

    public ZmodemSession(
        Func<byte[], CancellationToken, Task> writeAsync,
        Func<CancellationToken, ValueTask<byte>> readByteAsync,
        Action<string>? trace = null)
    {
        _writeAsync = writeAsync;
        _readByteAsync = readByteAsync;
        _trace = trace;
    }

    public async Task<ZmodemTransferResult> ReceiveAsync(
        string destinationFolder,
        CancellationToken cancellationToken,
        bool sendInitialHeader = true)
    {
        Directory.CreateDirectory(destinationFolder);
        var received = new List<string>();
        Trace($"RX session start destination=\"{destinationFolder}\" sendInitialHeader={sendInitialHeader}");
        if (sendInitialHeader)
            await SendReceiveInitAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var header = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
            switch (header.Type)
            {
                case ZmodemHeaderType.ZRQINIT:
                    await SendReceiveInitAsync(cancellationToken).ConfigureAwait(false);
                    break;

                case ZmodemHeaderType.ZSINIT:
                    _ = await ReadDataSubpacketAsync(cancellationToken).ConfigureAwait(false);
                    await SendHeaderHexAsync(ZmodemHeaderType.ZACK, 0, cancellationToken).ConfigureAwait(false);
                    break;

                case ZmodemHeaderType.ZFILE:
                    var saved = await ReceiveFileAsync(destinationFolder, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(saved))
                        received.Add(saved);
                    break;

                case ZmodemHeaderType.ZFIN:
                    await SendHeaderHexAsync(ZmodemHeaderType.ZFIN, 0, cancellationToken).ConfigureAwait(false);
                    // Per ZMODEM spec only the sender sends "OO" after receiving our ZFIN;
                    // consume the sender's "OO" briefly so it does not leak onto the terminal.
                    await DrainOverAndOutAsync(cancellationToken).ConfigureAwait(false);
                    return new ZmodemTransferResult(received);

                case ZmodemHeaderType.ZABORT:
                case ZmodemHeaderType.ZCAN:
                    throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");

                default:
                    await SendReceiveInitAsync(cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    public async Task<ZmodemTransferResult> SendAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken)
    {
        Trace($"TX session start files={filePaths.Count}");
        var files = filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .ToArray();
        if (files.Length == 0)
            return new ZmodemTransferResult([]);

        var receiver = await WaitForReceiverInitAsync(cancellationToken).ConfigureAwait(false);
        _peerSupportsCrc32 = (receiver.Zf0 & ZmodemConstants.CANFC32) != 0;
        Trace($"TX peer init zf0=0x{receiver.Zf0:x2} crc32={_peerSupportsCrc32}");
        if (!_peerSupportsCrc32)
            throw new NotSupportedException("The remote ZMODEM receiver did not advertise CRC32 support.");

        var sent = new List<string>();
        foreach (var file in files)
        {
            if (await SendFileAsync(file, cancellationToken).ConfigureAwait(false))
                sent.Add(file);
        }

        await FinishSendAsync(cancellationToken).ConfigureAwait(false);
        return new ZmodemTransferResult(sent);
    }

    public Task CancelAsync(CancellationToken cancellationToken) =>
        WriteRawAsync(ZmodemConstants.CancelSequence, cancellationToken);

    private async Task DrainOverAndOutAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
        for (var i = 0; i < 2; i++)
        {
            try
            {
                var b = await _readByteAsync(timeout.Token).ConfigureAwait(false);
                if (b != (byte)'O')
                    break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task<string?> ReceiveFileAsync(string destinationFolder, CancellationToken cancellationToken)
    {
        var packet = await ReadDataSubpacketAsync(cancellationToken).ConfigureAwait(false);
        var info = ZmodemFileInfo.Parse(packet.Data.Span);
        Trace($"RX file metadata name=\"{info.FileName}\" size={info.Size?.ToString() ?? "unknown"}");
        if (string.IsNullOrWhiteSpace(info.FileName))
        {
            await SendHeaderHexAsync(ZmodemHeaderType.ZSKIP, 0, cancellationToken).ConfigureAwait(false);
            return null;
        }

        // Open the destination file atomically before sending ZRPOS so concurrent downloads
        // with the same filename cannot race on File.Exists/CreateNew after streaming begins.
        var (destination, output) = CreateUniqueDestinationFile(destinationFolder, info.FileName);
        Trace($"RX file destination=\"{destination}\"");

        var completed = false;
        long offset = 0;
        try
        {
            await SendHeaderHexAsync(ZmodemHeaderType.ZRPOS, 0, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var header = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
                switch (header.Type)
                {
                    case ZmodemHeaderType.ZDATA:
                        if (header.Argument != offset)
                        {
                            await SendHeaderHexAsync(ZmodemHeaderType.ZRPOS, offset, cancellationToken).ConfigureAwait(false);
                            break;
                        }

                        await ReceiveDataBlocksAsync(output, offset, value => offset = value, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case ZmodemHeaderType.ZEOF:
                        if (header.Argument != offset)
                        {
                            await SendHeaderHexAsync(ZmodemHeaderType.ZRPOS, offset, cancellationToken).ConfigureAwait(false);
                            break;
                        }

                        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        await output.DisposeAsync().ConfigureAwait(false);
                        output = null;
                        completed = true;
                        if (info.ModifiedAt is not null)
                            TrySetLastWriteTime(destination, info.ModifiedAt.Value);
                        await SendReceiveInitAsync(cancellationToken).ConfigureAwait(false);
                        return destination;

                    case ZmodemHeaderType.ZSKIP:
                        return null;

                    case ZmodemHeaderType.ZFIN:
                        await SendHeaderHexAsync(ZmodemHeaderType.ZFIN, 0, cancellationToken).ConfigureAwait(false);
                        throw new InvalidDataException("Remote ended the ZMODEM transfer before finishing the file.");

                    case ZmodemHeaderType.ZABORT:
                    case ZmodemHeaderType.ZCAN:
                        throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");

                    default:
                        await SendHeaderHexAsync(ZmodemHeaderType.ZRPOS, offset, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            if (output is not null)
                await output.DisposeAsync().ConfigureAwait(false);
            if (!completed)
            {
                try { File.Delete(destination); } catch { /* best-effort partial file cleanup */ }
            }
        }
    }

    private async Task ReceiveDataBlocksAsync(
        Stream output,
        long initialOffset,
        Action<long> updateOffset,
        CancellationToken cancellationToken)
    {
        var offset = initialOffset;

        while (true)
        {
            var packet = await ReadDataSubpacketAsync(cancellationToken).ConfigureAwait(false);
            if (packet.Data.Length > 0)
            {
                await output.WriteAsync(packet.Data, cancellationToken).ConfigureAwait(false);
                offset += packet.Data.Length;
                updateOffset(offset);
            }

            switch (packet.End)
            {
                case ZmodemFrameEnd.ZCRCG:
                    continue;
                case ZmodemFrameEnd.ZCRCQ:
                    await SendHeaderHexAsync(ZmodemHeaderType.ZACK, offset, cancellationToken).ConfigureAwait(false);
                    continue;
                case ZmodemFrameEnd.ZCRCW:
                    await SendHeaderHexAsync(ZmodemHeaderType.ZACK, offset, cancellationToken).ConfigureAwait(false);
                    return;
                case ZmodemFrameEnd.ZCRCE:
                    return;
                default:
                    throw new InvalidDataException("Unsupported ZMODEM data frame terminator.");
            }
        }
    }

    private async Task<ZmodemHeader> WaitForReceiverInitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var header = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
            switch (header.Type)
            {
                case ZmodemHeaderType.ZRINIT:
                    return header;
                case ZmodemHeaderType.ZCHALLENGE:
                    await SendHeaderHexAsync(ZmodemHeaderType.ZACK, header.Argument, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case ZmodemHeaderType.ZABORT:
                case ZmodemHeaderType.ZCAN:
                    throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");
            }
        }
    }

    private async Task<bool> SendFileAsync(string filePath, CancellationToken cancellationToken)
    {
        var info = new FileInfo(filePath);
        var metadata = ZmodemFileInfo.Build(Path.GetFileName(filePath), info.Length, info.LastWriteTimeUtc);

        while (true)
        {
            await SendHeaderBinary32Async(
                    ZmodemHeaderType.ZFILE,
                    HeaderBytesForFlags(zf0: ZmodemConstants.ZCBIN),
                    cancellationToken)
                .ConfigureAwait(false);
            await SendDataSubpacketAsync(metadata, ZmodemFrameEnd.ZCRCW, cancellationToken).ConfigureAwait(false);

            var response = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
            switch (response.Type)
            {
                case ZmodemHeaderType.ZRPOS:
                    await SendFileDataAsync(filePath, response.Argument, cancellationToken).ConfigureAwait(false);
                    return true;
                case ZmodemHeaderType.ZSKIP:
                    return false;
                case ZmodemHeaderType.ZRINIT:
                    continue;
                case ZmodemHeaderType.ZABORT:
                case ZmodemHeaderType.ZCAN:
                    throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");
            }
        }
    }

    private async Task SendFileDataAsync(string filePath, long offset, CancellationToken cancellationToken)
    {
        const int maxRetries = 10;
        await using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[8192];
        var position = Math.Clamp(offset, 0, input.Length);
        var retries = 0;

        while (true)
        {
            input.Seek(position, SeekOrigin.Begin);
            if (position < input.Length)
            {
                await SendHeaderBinary32Async(ZmodemHeaderType.ZDATA, position, cancellationToken).ConfigureAwait(false);

                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    position += read;
                    var end = input.Position >= input.Length ? ZmodemFrameEnd.ZCRCE : ZmodemFrameEnd.ZCRCG;
                    await SendDataSubpacketAsync(buffer.AsMemory(0, read), end, cancellationToken).ConfigureAwait(false);
                }
            }

            await SendHeaderBinary32Async(ZmodemHeaderType.ZEOF, position, cancellationToken).ConfigureAwait(false);

            var retryRequested = false;
            while (!retryRequested)
            {
                var header = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
                switch (header.Type)
                {
                    case ZmodemHeaderType.ZRINIT:
                        return;
                    case ZmodemHeaderType.ZRPOS:
                        if (++retries > maxRetries)
                            throw new InvalidDataException("ZMODEM upload failed after too many ZRPOS retries.");
                        if (header.Argument < 0 || header.Argument > input.Length)
                            throw new InvalidDataException($"Remote requested invalid ZMODEM offset {header.Argument}.");
                        position = header.Argument;
                        retryRequested = true;
                        break;
                    case ZmodemHeaderType.ZSKIP:
                        return;
                    case ZmodemHeaderType.ZABORT:
                    case ZmodemHeaderType.ZCAN:
                        throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");
                }
            }
        }
    }

    private async Task FinishSendAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendHeaderHexAsync(ZmodemHeaderType.ZFIN, 0, cancellationToken).ConfigureAwait(false);
            var header = await ReadHeaderAsync(HeaderTimeout, cancellationToken).ConfigureAwait(false);
            if (header.Type == ZmodemHeaderType.ZFIN)
            {
                await WriteRawAsync(Encoding.ASCII.GetBytes("OO"), cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    private Task SendReceiveInitAsync(CancellationToken cancellationToken) =>
        SendHeaderHexAsync(
            ZmodemHeaderType.ZRINIT,
            HeaderBytesForFlags(
                zf0: ZmodemConstants.CANFDX | ZmodemConstants.CANOVIO | ZmodemConstants.CANBRK | ZmodemConstants.CANFC32),
            cancellationToken);

    private async Task<ZmodemHeader> ReadHeaderAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var token = cancellationToken;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        token = timeoutCts.Token;

        try
        {
            Trace($"RX header wait timeout={timeout.TotalSeconds:0.#}s");
            var canCount = 0;
            while (true)
            {
                var b = await ReadRawByteAsync(token).ConfigureAwait(false);
                if (b == ZmodemConstants.CAN)
                {
                    if (++canCount >= 5)
                        throw new ZmodemTransferCanceledException("Remote sent ZMODEM cancel.");
                }
                else
                {
                    canCount = 0;
                }

                if (b != ZmodemConstants.ZPAD)
                    continue;

                do
                {
                    b = await ReadRawByteAsync(token).ConfigureAwait(false);
                } while (b == ZmodemConstants.ZPAD);

                if (b != ZmodemConstants.ZDLE)
                    continue;

                var format = await ReadRawByteAsync(token).ConfigureAwait(false);
                var header = format switch
                {
                    ZmodemConstants.ZHEX => await ReadHexHeaderAsync(token).ConfigureAwait(false),
                    ZmodemConstants.ZBIN => await ReadBinary16HeaderAsync(token).ConfigureAwait(false),
                    ZmodemConstants.ZBIN32 => await ReadBinary32HeaderAsync(token).ConfigureAwait(false),
                    _ => null,
                };

                if (header is null)
                    continue;

                var value = header.Value;
                _lastHeaderFormat = value.Format;
                Trace(
                    $"RX header type={value.Type} format={value.Format} arg={value.Argument} zf0=0x{value.Zf0:x2} zf1=0x{value.Zf1:x2} zf2=0x{value.Zf2:x2} zf3=0x{value.Zf3:x2}");
                return value;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Trace("RX header timeout");
            throw new TimeoutException("Timed out waiting for a ZMODEM header.");
        }
    }

    private async Task<ZmodemHeader?> ReadHexHeaderAsync(CancellationToken cancellationToken)
    {
        var bytes = new byte[7];
        for (var i = 0; i < bytes.Length; i++)
        {
            var parsed = await TryReadHexByteAsync(cancellationToken).ConfigureAwait(false);
            if (parsed is null)
            {
                Trace("RX hex header contained non-hex byte; resyncing");
                return null;
            }
            bytes[i] = parsed.Value;
        }

        var expected = ZmodemCrc.Crc16(bytes.AsSpan(0, 5));
        var actual = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(5, 2));
        if (expected != actual)
        {
            Trace($"RX hex header CRC mismatch expected=0x{expected:x4} actual=0x{actual:x4}");
            return null;
        }

        await ConsumeHexHeaderLineEndAsync(cancellationToken).ConfigureAwait(false);
        return ZmodemHeader.FromBytes(ZmodemHeaderFormat.Hex, bytes.AsSpan(0, 5));
    }

    private async Task<ZmodemHeader?> ReadBinary16HeaderAsync(CancellationToken cancellationToken)
    {
        var bytes = new byte[7];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = await ReadEscapedDataByteAsync(cancellationToken).ConfigureAwait(false);

        var expected = ZmodemCrc.Crc16(bytes.AsSpan(0, 5));
        var actual = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(5, 2));
        if (expected != actual)
        {
            Trace($"RX bin16 header CRC mismatch expected=0x{expected:x4} actual=0x{actual:x4}");
            return null;
        }

        return ZmodemHeader.FromBytes(ZmodemHeaderFormat.Bin16, bytes.AsSpan(0, 5));
    }

    private async Task<ZmodemHeader?> ReadBinary32HeaderAsync(CancellationToken cancellationToken)
    {
        var bytes = new byte[9];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = await ReadEscapedDataByteAsync(cancellationToken).ConfigureAwait(false);

        var expected = ZmodemCrc.Crc32(bytes.AsSpan(0, 5));
        var actual = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5, 4));
        if (expected != actual)
        {
            Trace($"RX bin32 header CRC mismatch expected=0x{expected:x8} actual=0x{actual:x8}");
            return null;
        }

        return ZmodemHeader.FromBytes(ZmodemHeaderFormat.Bin32, bytes.AsSpan(0, 5));
    }

    private async Task ConsumeHexHeaderLineEndAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 4; i++)
        {
            var b = await TryReadRawByteAsync(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
            if (b is null)
                return;
            if (b.Value is not (ZmodemConstants.CR or ZmodemConstants.CR_HIGH or ZmodemConstants.LF or ZmodemConstants.LF_HIGH or ZmodemConstants.XON))
            {
                PushBack(b.Value);
                return;
            }
        }
    }

    private async Task<byte?> TryReadHexByteAsync(CancellationToken cancellationToken)
    {
        var hi = FromHex(await ReadRawByteAsync(cancellationToken).ConfigureAwait(false));
        if (hi < 0)
            return null;
        var lo = FromHex(await ReadRawByteAsync(cancellationToken).ConfigureAwait(false));
        if (lo < 0)
            return null;

        return (byte)((hi << 4) | lo);
    }

    private static int FromHex(byte b) =>
        b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
            >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
            >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
            _ => -1,
        };

    private async Task<ZmodemDataSubpacket> ReadDataSubpacketAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(HeaderTimeout);
        var token = timeoutCts.Token;

        var rxCount = 0;
        ZmodemFrameEnd end;

        try
        {
            while (true)
            {
                var item = await ReadEscapedDataOrFrameEndAsync(token).ConfigureAwait(false);
                if (item.FrameEnd is not null)
                {
                    end = item.FrameEnd.Value;
                    break;
                }

                if (rxCount >= MaxDataSubpacketBytes)
                {
                    Trace($"RX data subpacket exceeded {MaxDataSubpacketBytes} bytes without a frame end");
                    throw new InvalidDataException(
                        $"ZMODEM data subpacket exceeded {MaxDataSubpacketBytes} bytes without a frame terminator.");
                }

                if (rxCount == _rxBuffer.Length)
                    Array.Resize(ref _rxBuffer, Math.Min(MaxDataSubpacketBytes, _rxBuffer.Length * 2));
                _rxBuffer[rxCount++] = item.Byte!.Value;
            }

            if (_lastHeaderFormat == ZmodemHeaderFormat.Bin32)
            {
                var crcBytes = new byte[4];
                for (var i = 0; i < crcBytes.Length; i++)
                    crcBytes[i] = await ReadEscapedDataByteAsync(token).ConfigureAwait(false);

                var expected = ZmodemCrc.Crc32(_rxBuffer.AsSpan(0, rxCount), (byte)end);
                var actual = BinaryPrimitives.ReadUInt32LittleEndian(crcBytes);
                if (expected != actual)
                {
                    Trace($"RX data CRC32 mismatch end={end} len={rxCount} expected=0x{expected:x8} actual=0x{actual:x8}");
                    throw new InvalidDataException("ZMODEM CRC32 mismatch.");
                }
            }
            else
            {
                var crcBytes = new byte[2];
                for (var i = 0; i < crcBytes.Length; i++)
                    crcBytes[i] = await ReadEscapedDataByteAsync(token).ConfigureAwait(false);

                var expected = ZmodemCrc.Crc16(_rxBuffer.AsSpan(0, rxCount), (byte)end);
                var actual = BinaryPrimitives.ReadUInt16BigEndian(crcBytes);
                if (expected != actual)
                {
                    Trace($"RX data CRC16 mismatch end={end} len={rxCount} expected=0x{expected:x4} actual=0x{actual:x4}");
                    throw new InvalidDataException("ZMODEM CRC16 mismatch.");
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Trace("RX data subpacket timeout");
            throw new TimeoutException("Timed out waiting for ZMODEM data.");
        }

        Trace($"RX data end={end} len={rxCount} crcFormat={_lastHeaderFormat}");
        return new ZmodemDataSubpacket(_rxBuffer.AsMemory(0, rxCount), end);
    }

    // ValueTask on the per-byte reads: with the queue handing bytes out synchronously
    // these almost never suspend, and Task would allocate on every one of them.
    private async ValueTask<byte> ReadEscapedDataByteAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var item = await ReadEscapedDataOrFrameEndAsync(cancellationToken).ConfigureAwait(false);
            if (item.Byte is not null)
                return item.Byte.Value;
        }
    }

    private async ValueTask<ZmodemEscapedRead> ReadEscapedDataOrFrameEndAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var b = await ReadRawByteAsync(cancellationToken).ConfigureAwait(false);
            if (b is ZmodemConstants.XON or ZmodemConstants.XOFF or ZmodemConstants.XON_HIGH or ZmodemConstants.XOFF_HIGH)
                continue;

            if (b != ZmodemConstants.ZDLE)
                return ZmodemEscapedRead.Data(b);

            var escaped = await ReadRawByteAsync(cancellationToken).ConfigureAwait(false);
            if (escaped == ZmodemConstants.CAN)
            {
                var canCount = 2; // leading ZDLE (0x18) + escaped CAN (0x18)
                while (canCount < 5)
                {
                    var next = await ReadRawByteAsync(cancellationToken).ConfigureAwait(false);
                    if (next == ZmodemConstants.CAN)
                    {
                        canCount++;
                        continue;
                    }

                    PushBack(next);
                    break;
                }

                if (canCount >= 5)
                    throw new ZmodemTransferCanceledException("Remote cancelled the ZMODEM transfer.");
                return ZmodemEscapedRead.Data(ZmodemConstants.CAN);
            }

            if (escaped is (byte)ZmodemFrameEnd.ZCRCE
                or (byte)ZmodemFrameEnd.ZCRCG
                or (byte)ZmodemFrameEnd.ZCRCQ
                or (byte)ZmodemFrameEnd.ZCRCW)
            {
                return ZmodemEscapedRead.End((ZmodemFrameEnd)escaped);
            }

            if (escaped == ZmodemConstants.ZRUB0)
                return ZmodemEscapedRead.Data(0x7f);
            if (escaped == ZmodemConstants.ZRUB1)
                return ZmodemEscapedRead.Data(0xff);
            if ((escaped & 0x60) == 0x40)
                return ZmodemEscapedRead.Data((byte)(escaped ^ 0x40));

            return ZmodemEscapedRead.Data(escaped);
        }
    }

    private ValueTask<byte> ReadRawByteAsync(CancellationToken cancellationToken)
    {
        if (_pushback.Count > 0)
            return ValueTask.FromResult(_pushback.Dequeue());

        return _readByteAsync(cancellationToken);
    }

    private async Task<byte?> TryReadRawByteAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await ReadRawByteAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private void PushBack(byte b) => _pushback.Enqueue(b);

    private Task SendHeaderHexAsync(ZmodemHeaderType type, long argument, CancellationToken cancellationToken)
    {
        Span<byte> payload = stackalloc byte[4];
        FillPositionBytes(payload, argument);
        return SendHeaderHexAsync(type, payload, cancellationToken);
    }

    private Task SendHeaderHexAsync(
        ZmodemHeaderType type,
        ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken)
    {
        Span<byte> header = stackalloc byte[5];
        FillHeaderBytes(header, type, payload);
        var crc = ZmodemCrc.Crc16(header);

        var output = new List<byte>(32) { ZmodemConstants.ZPAD, ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZHEX };
        AppendHex(output, header);
        AppendHex(output, (byte)(crc >> 8));
        AppendHex(output, (byte)crc);
        output.Add(ZmodemConstants.CR);
        output.Add(ZmodemConstants.LF_HIGH);
        if (type is not (ZmodemHeaderType.ZFIN or ZmodemHeaderType.ZACK))
            output.Add(ZmodemConstants.XON);
        Trace($"TX header type={type} format=Hex payload={FormatHex(payload)} crc=0x{crc:x4}");
        return WriteRawAsync(output.ToArray(), cancellationToken);
    }

    private Task SendHeaderBinary32Async(ZmodemHeaderType type, long argument, CancellationToken cancellationToken)
    {
        Span<byte> payload = stackalloc byte[4];
        FillPositionBytes(payload, argument);
        return SendHeaderBinary32Async(type, payload, cancellationToken);
    }

    private Task SendHeaderBinary32Async(
        ZmodemHeaderType type,
        ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken)
    {
        Span<byte> header = stackalloc byte[5];
        FillHeaderBytes(header, type, payload);
        var crc = ZmodemCrc.Crc32(header);

        var output = new List<byte>(32) { ZmodemConstants.ZPAD, ZmodemConstants.ZDLE, ZmodemConstants.ZBIN32 };
        AppendEscaped(output, header);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, crc);
        AppendEscaped(output, crcBytes);
        Trace($"TX header type={type} format=Bin32 payload={FormatHex(payload)} crc=0x{crc:x8}");
        return WriteRawAsync(output.ToArray(), cancellationToken);
    }

    private Task SendDataSubpacketAsync(ReadOnlyMemory<byte> data, ZmodemFrameEnd end, CancellationToken cancellationToken)
    {
        var output = _txSubpacketBuffer;
        output.Clear();
        if (output.Capacity < data.Length + 16)
            output.Capacity = data.Length + 16;
        AppendEscaped(output, data.Span);
        output.Add(ZmodemConstants.ZDLE);
        output.Add((byte)end);

        var crc = ZmodemCrc.Crc32(data.Span, (byte)end);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, crc);
        AppendEscaped(output, crcBytes);
        if (end == ZmodemFrameEnd.ZCRCW)
            output.Add(ZmodemConstants.XON);

        Trace($"TX data end={end} len={data.Length} crc32=0x{crc:x8}");
        return WriteRawAsync(output.ToArray(), cancellationToken);
    }

    private Task WriteRawAsync(byte[] bytes, CancellationToken cancellationToken) =>
        _writeAsync(bytes, cancellationToken);

    private void Trace(string message) => _trace?.Invoke(message);

    private static string FormatHex(ReadOnlySpan<byte> bytes) =>
        BitConverter.ToString(bytes.ToArray());

    private static void FillHeaderBytes(Span<byte> header, ZmodemHeaderType type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
            throw new ArgumentException("ZMODEM header payload must be exactly 4 bytes.", nameof(payload));

        header[0] = (byte)type;
        payload.CopyTo(header[1..]);
    }

    private static void FillPositionBytes(Span<byte> payload, long argument)
    {
        if (payload.Length != 4)
            throw new ArgumentException("ZMODEM position payload must be exactly 4 bytes.", nameof(payload));

        var arg = unchecked((uint)argument);
        payload[0] = (byte)arg;
        payload[1] = (byte)(arg >> 8);
        payload[2] = (byte)(arg >> 16);
        payload[3] = (byte)(arg >> 24);
    }

    private static byte[] HeaderBytesForFlags(int zf0 = 0, int zf1 = 0, int zf2 = 0, int zf3 = 0) =>
    [
        (byte)zf3,
        (byte)zf2,
        (byte)zf1,
        (byte)zf0,
    ];

    private static void AppendHex(List<byte> output, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            AppendHex(output, b);
    }

    private static void AppendHex(List<byte> output, byte b)
    {
        const string digits = "0123456789abcdef";
        output.Add((byte)digits[b >> 4]);
        output.Add((byte)digits[b & 0x0f]);
    }

    private static void AppendEscaped(List<byte> output, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            AppendEscaped(output, b);
    }

    private static void AppendEscaped(List<byte> output, byte b)
    {
        if (ShouldEscape(b))
        {
            output.Add(ZmodemConstants.ZDLE);
            if (b == 0x7f)
                output.Add(ZmodemConstants.ZRUB0);
            else if (b == 0xff)
                output.Add(ZmodemConstants.ZRUB1);
            else
                output.Add((byte)(b ^ 0x40));
            return;
        }

        output.Add(b);
    }

    private static bool ShouldEscape(byte b) =>
        b == ZmodemConstants.ZDLE
        || b is ZmodemConstants.XON or ZmodemConstants.XOFF or ZmodemConstants.XON_HIGH or ZmodemConstants.XOFF_HIGH
        || b < 0x20
        || b == 0x7f
        || (b >= 0x80 && b < 0xa0)
        || b == 0xff;

    private static (string Path, FileStream Stream) CreateUniqueDestinationFile(string folder, string remoteFileName)
    {
        var fileName = SanitizeRemoteFileName(remoteFileName);
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 0; ; i++)
        {
            var candidate = i == 0
                ? Path.Combine(folder, fileName)
                : Path.Combine(folder, $"{name} ({i}){extension}");
            try
            {
                var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                return (candidate, stream);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183)
            {
                // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS: try next suffix.
            }
        }
    }

    private static string SanitizeRemoteFileName(string remoteFileName)
    {
        var normalized = remoteFileName.Replace('\\', '/');
        var fileName = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(fileName))
            return "download";

        foreach (var c in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(c, '_');

        fileName = fileName.Trim().TrimEnd('.', ' ');
        if (fileName.Length == 0 || fileName is "." or "..")
            return "download";

        var dotIndex = fileName.IndexOf('.');
        var stem = dotIndex >= 0 ? fileName[..dotIndex] : fileName;
        if (IsReservedWindowsDeviceName(stem))
            fileName = "_" + fileName;

        return fileName;
    }

    private static bool IsReservedWindowsDeviceName(string stem) =>
        stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
        || (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9');

    private static void TrySetLastWriteTime(string path, DateTimeOffset modifiedAt)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, modifiedAt.UtcDateTime);
        }
        catch
        {
            // Best effort only; the transfer has already completed.
        }
    }
}

internal enum ZmodemHeaderFormat
{
    Hex,
    Bin16,
    Bin32,
}

internal enum ZmodemHeaderType : byte
{
    ZRQINIT = 0,
    ZRINIT = 1,
    ZSINIT = 2,
    ZACK = 3,
    ZFILE = 4,
    ZSKIP = 5,
    ZNAK = 6,
    ZABORT = 7,
    ZFIN = 8,
    ZRPOS = 9,
    ZDATA = 10,
    ZEOF = 11,
    ZFERR = 12,
    ZCRC = 13,
    ZCHALLENGE = 14,
    ZCOMPL = 15,
    ZCAN = 16,
    ZFREECNT = 17,
    ZCOMMAND = 18,
    ZSTDERR = 19,
}

internal enum ZmodemFrameEnd : byte
{
    ZCRCE = (byte)'h',
    ZCRCG = (byte)'i',
    ZCRCQ = (byte)'j',
    ZCRCW = (byte)'k',
}

internal readonly record struct ZmodemHeader(
    ZmodemHeaderType Type,
    long Argument,
    ZmodemHeaderFormat Format,
    byte Zf0,
    byte Zf1,
    byte Zf2,
    byte Zf3)
{
    public static ZmodemHeader FromBytes(ZmodemHeaderFormat format, ReadOnlySpan<byte> bytes)
    {
        var arg = (uint)bytes[1]
                  | ((uint)bytes[2] << 8)
                  | ((uint)bytes[3] << 16)
                  | ((uint)bytes[4] << 24);
        return new ZmodemHeader(
            (ZmodemHeaderType)bytes[0],
            arg,
            format,
            bytes[4],
            bytes[3],
            bytes[2],
            bytes[1]);
    }
}

internal readonly record struct ZmodemDataSubpacket(ReadOnlyMemory<byte> Data, ZmodemFrameEnd End);

internal readonly record struct ZmodemEscapedRead(byte? Byte, ZmodemFrameEnd? FrameEnd)
{
    public static ZmodemEscapedRead Data(byte value) => new(value, null);

    public static ZmodemEscapedRead End(ZmodemFrameEnd value) => new(null, value);
}

internal sealed record ZmodemFileInfo(string FileName, long? Size, DateTimeOffset? ModifiedAt)
{
    public static ZmodemFileInfo Parse(ReadOnlySpan<byte> data)
    {
        var firstNull = data.IndexOf((byte)0);
        if (firstNull < 0)
            return new ZmodemFileInfo(Encoding.UTF8.GetString(data).Trim(), null, null);

        var name = Encoding.UTF8.GetString(data[..firstNull]).Trim();
        var afterFirstNull = data[(firstNull + 1)..];
        var secondNull = afterFirstNull.IndexOf((byte)0);
        var metadataSlice = secondNull >= 0 ? afterFirstNull[..secondNull] : afterFirstNull;
        var metadata = metadataSlice.Length > 0
            ? Encoding.ASCII.GetString(metadataSlice)
            : "";
        var parts = metadata.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        long? size = parts.Length > 0 && long.TryParse(parts[0], out var parsedSize) ? parsedSize : null;
        DateTimeOffset? modified = null;
        if (parts.Length > 1 && TryParseOctalInt64(parts[1], out var unixSeconds))
        {
            try
            {
                modified = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                modified = null;
            }
        }

        return new ZmodemFileInfo(name, size, modified);
    }

    private static bool TryParseOctalInt64(string text, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var ch in text)
        {
            if (ch is < '0' or > '7')
                return false;
            if (value > (long.MaxValue - (ch - '0')) / 8)
                return false;
            value = value * 8 + (ch - '0');
        }

        return true;
    }

    public static byte[] Build(string fileName, long size, DateTime modifiedUtc)
    {
        var unixSeconds = Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc)).ToUnixTimeSeconds());
        var octalModified = Convert.ToString(unixSeconds, 8);
        var text = $"{fileName}\0{size} {octalModified} 100644 0 1 {size}\0";
        return Encoding.UTF8.GetBytes(text);
    }
}

internal static class ZmodemCrc
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly ushort[] Crc16Table = BuildCrc16Table();

    public static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        var crc = 0;
        foreach (var b in bytes)
            crc = UpdateCrc16(crc, b);

        return (ushort)crc;
    }

    public static ushort Crc16(ReadOnlySpan<byte> bytes, byte end)
    {
        var crc = 0;
        foreach (var b in bytes)
            crc = UpdateCrc16(crc, b);

        crc = UpdateCrc16(crc, end);
        return (ushort)crc;
    }

    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xffffffffu;
        foreach (var b in bytes)
            crc = UpdateCrc32(crc, b);

        return ~crc;
    }

    public static uint Crc32(ReadOnlySpan<byte> bytes, byte end)
    {
        var crc = 0xffffffffu;
        foreach (var b in bytes)
            crc = UpdateCrc32(crc, b);

        crc = UpdateCrc32(crc, end);
        return ~crc;
    }

    private static int UpdateCrc16(int crc, byte b) =>
        (Crc16Table[((crc >> 8) ^ b) & 0xff] ^ (crc << 8)) & 0xffff;

    private static uint UpdateCrc32(uint crc, byte b) =>
        Crc32Table[(crc ^ b) & 0xff] ^ (crc >> 8);

    /// <summary>
    /// CRC-16/XMODEM, the same polynomial the bit-by-bit loop used to walk. Every
    /// 16-bit ZMODEM header and subpacket runs through this, so pay the eight shifts
    /// per byte once at startup rather than on every byte received.
    /// </summary>
    private static ushort[] BuildCrc16Table()
    {
        var table = new ushort[256];
        for (var i = 0; i < table.Length; i++)
        {
            var crc = i << 8;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
            table[i] = (ushort)crc;
        }

        return table;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            table[i] = crc;
        }

        return table;
    }
}

internal static class ZmodemConstants
{
    public const byte ZPAD = (byte)'*';
    public const byte ZDLE = 0x18;
    public const byte ZBIN = (byte)'A';
    public const byte ZHEX = (byte)'B';
    public const byte ZBIN32 = (byte)'C';
    public const byte ZRUB0 = (byte)'l';
    public const byte ZRUB1 = (byte)'m';
    public const byte XON = 0x11;
    public const byte XOFF = 0x13;
    public const byte XON_HIGH = 0x91;
    public const byte XOFF_HIGH = 0x93;
    public const byte CR = 0x0d;
    public const byte CR_HIGH = 0x8d;
    public const byte LF = 0x0a;
    public const byte LF_HIGH = 0x8a;
    public const byte CAN = 0x18;

    public const int CANFDX = 0x01;
    public const int CANOVIO = 0x02;
    public const int CANBRK = 0x04;
    public const int CANFC32 = 0x20;
    public const int ZCBIN = 0x01;

    public static readonly byte[] CancelSequence =
    [
        CAN, CAN, CAN, CAN, CAN,
        0x08, 0x08, 0x08, 0x08, 0x08,
    ];
}
