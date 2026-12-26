using JeekTools.Agents.Terminal;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace JeekRemoteManager.Services;

/// <summary>
/// Plain-text transcript of one terminal session, written under
/// <c>%LocalAppData%\JeekRemoteManager\SessionLogs</c>. What lands in the file is what the
/// terminal decoded — already in the session's encoding — with escape sequences removed,
/// so the log reads like the screen rather than like a byte dump.
/// </summary>
/// <remarks>
/// Fed from the output frame drain on the UI thread, so <see cref="Write"/> only enqueues
/// onto a channel bounded by pending character budget (<see cref="DefaultMaxPendingChars"/>)
/// and never blocks the UI thread; if output far outpaces disk writes, excess chunks are
/// dropped with an omission notice rather than growing memory without bound. A single
/// background writer strips ANSI sequences, writes to disk, and flushes every second while
/// dirty. <see cref="Dispose"/> drains the queue, writes the footer, and closes the stream.
/// Machine-local (never in portable data): transcripts can hold anything a server printed,
/// and they belong to this machine.
/// </remarks>
public sealed class TerminalSessionLog : IDisposable
{
    public const long DefaultMaxPendingChars = 4 * 1024 * 1024;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);

    private readonly record struct QueueItem(string? Text, TaskCompletionSource? FlushSignal);

    private readonly StreamWriter _writer;
    private readonly Channel<QueueItem> _queue;
    private readonly Task _writerTask;
    private readonly AnsiTextStripper _stripper = new();
    private readonly long _maxPendingChars;
    private long _pendingChars;
    private long _droppedChunks;
    private long _totalDroppedChunks;
    private volatile bool _writeFailed;
    private int _disposed;

    private TerminalSessionLog(string path, long maxPendingChars)
    {
        Path = path;
        _maxPendingChars = Math.Max(1024, maxPendingChars);
        _writer = new StreamWriter(
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _queue = Channel.CreateUnbounded<QueueItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        _writerTask = Task.Run(RunWriterLoopAsync);
    }

    public string Path { get; }

    /// <summary>Total chunks dropped because pending buffered output exceeded the memory cap.</summary>
    public long DroppedChunkCount => Interlocked.Read(ref _totalDroppedChunks);

    /// <summary>Folder all transcripts are written to.</summary>
    public static string Folder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekRemoteManager",
        "SessionLogs");

    /// <summary>Starts a new transcript named after the connection and the start time.</summary>
    public static TerminalSessionLog Create(
        string connectionName,
        string? folder = null,
        long maxPendingChars = DefaultMaxPendingChars)
    {
        var root = folder ?? Folder;
        Directory.CreateDirectory(root);
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = string.Concat((connectionName ?? "").Select(ch => invalid.Contains(ch) ? '_' : ch)).Trim();
        if (safe.Length == 0)
            safe = "session";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        for (var i = 1; ; i++)
        {
            var suffix = i == 1 ? "" : $"-{i}";
            var path = System.IO.Path.Combine(root, $"{safe}-{stamp}{suffix}.log");
            TerminalSessionLog log;
            try
            {
                log = new TerminalSessionLog(path, maxPendingChars);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183)
            {
                // Another process may start logging the same connection in this second.
                continue;
            }
            try
            {
                log.WriteHeader(connectionName ?? "");
                return log;
            }
            catch
            {
                log.Dispose();
                throw;
            }
        }
    }

    private void WriteHeader(string connectionName)
    {
        var header = $"# {connectionName} - session log started {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n";
        Interlocked.Add(ref _pendingChars, header.Length);
        if (!_queue.Writer.TryWrite(new QueueItem(header, null)))
            Interlocked.Add(ref _pendingChars, -header.Length);
    }

    /// <summary>Queues decoded terminal output; escape sequences are stripped off the UI thread.</summary>
    public void Write(string terminalText)
    {
        if (terminalText.Length == 0 || Volatile.Read(ref _disposed) != 0 || _writeFailed)
            return;

        var newPending = Interlocked.Add(ref _pendingChars, terminalText.Length);
        if (newPending > _maxPendingChars)
        {
            Interlocked.Add(ref _pendingChars, -terminalText.Length);
            Interlocked.Increment(ref _droppedChunks);
            Interlocked.Increment(ref _totalDroppedChunks);
            return;
        }

        if (!_queue.Writer.TryWrite(new QueueItem(terminalText, null)))
            Interlocked.Add(ref _pendingChars, -terminalText.Length);
    }

    public void Flush()
    {
        if (Volatile.Read(ref _disposed) != 0 || _writeFailed)
            return;

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new QueueItem(null, signal)))
            return;

        try
        {
            signal.Task.GetAwaiter().GetResult();
        }
        catch
        {
            // Best effort.
        }
    }

    private async Task RunWriterLoopAsync()
    {
        var dirty = false;
        var reader = _queue.Reader;
        try
        {
            while (true)
            {
                while (reader.TryRead(out var item))
                {
                    if (item.Text is not null)
                        Interlocked.Add(ref _pendingChars, -item.Text.Length);

                    if (!_writeFailed)
                    {
                        var omitted = Interlocked.Exchange(ref _droppedChunks, 0);
                        if (omitted > 0)
                        {
                            try
                            {
                                _writer.Write($"\n[session log: {omitted} output chunks omitted due to backlog]\n");
                                dirty = true;
                            }
                            catch
                            {
                                _writeFailed = true;
                                dirty = false;
                            }
                        }
                    }

                    if (item.Text is not null && !_writeFailed)
                    {
                        var plain = _stripper.Strip(item.Text);
                        if (plain.Length > 0)
                        {
                            try
                            {
                                _writer.Write(plain);
                                dirty = true;
                            }
                            catch
                            {
                                // Disk full or stream unavailable; keep the terminal session running.
                                _writeFailed = true;
                                dirty = false;
                            }
                        }
                    }

                    if (item.FlushSignal is not null)
                    {
                        FlushWriter(ref dirty);
                        item.FlushSignal.TrySetResult();
                    }
                }

                if (dirty)
                {
                    using var flushDelay = new CancellationTokenSource(FlushInterval);
                    try
                    {
                        if (!await reader.WaitToReadAsync(flushDelay.Token).ConfigureAwait(false))
                            break;
                    }
                    catch (OperationCanceledException)
                    {
                        FlushWriter(ref dirty);
                    }
                }
                else
                {
                    if (!await reader.WaitToReadAsync().ConfigureAwait(false))
                        break;
                }
            }
        }
        finally
        {
            // Unblock any concurrent Flush() waiters if the channel completed unexpectedly.
            while (reader.TryRead(out var leftover))
                leftover.FlushSignal?.TrySetResult();

            try
            {
                if (!_writeFailed)
                {
                    _writer.Write($"\n# session log ended {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n");
                    _writer.Flush();
                }
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                try { _writer.Dispose(); } catch (IOException) { /* Best effort. */ }
            }
        }
    }

    private void FlushWriter(ref bool dirty)
    {
        if (_writeFailed || !dirty)
            return;
        try
        {
            _writer.Flush();
            dirty = false;
        }
        catch
        {
            // Disk full or the file went away; keep the session running and stop retrying.
            _writeFailed = true;
            dirty = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _queue.Writer.TryComplete();
        try
        {
            _writerTask.GetAwaiter().GetResult();
        }
        catch
        {
            // Best effort.
        }
    }
}
