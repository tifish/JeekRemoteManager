using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class TerminalSessionTests
{
    [Theory]
    [InlineData("Append", 1, 20)]
    [InlineData("Drain", 4, 5)]
    public void TerminalSessionOutputBuffer_isolates_dropped_bytes_across_generations(
        string operation, int chunkMiB, int count)
    {
        var buffer = new TerminalSessionOutputBuffer();
        var chunk = new byte[chunkMiB * 1024 * 1024];
        // Flood generation 1 past MaxPendingBytes.
        for (var i = 0; i < count; i++)
            buffer.Append(chunk, generation: 1);
        Assert.True(buffer.DroppedByteCount > 0);

        // Moving to generation 2 clears stale generation-1 dropped telemetry and does not
        // count dropped generation-1 chunks as generation-2 loss.
        if (operation == "Append")
            buffer.Append(chunk, generation: 2);
        else
            Assert.Empty(buffer.Drain(generation: 2));
        Assert.Equal(0, buffer.TakeDroppedByteCount());
    }

    [Fact]
    public void TerminalSessionLog_flushes_synchronously_and_writes_footer_on_dispose()
    {
        using var temp = new TestDirectory();
        var dir = temp.Path;
        string logPath;
        using (var log = TerminalSessionLog.Create("audit-host", dir))
        {
            logPath = log.Path;
            log.Write("\u001b[32mhello\u001b[0m world\r\n");
            log.Flush();

            using var reader = new StreamReader(
                new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var midContent = reader.ReadToEnd();
            Assert.Contains("hello world\n", midContent);
        }

        var finalContent = File.ReadAllText(logPath);
        Assert.Contains("hello world\n", finalContent);
        Assert.Contains("# session log ended", finalContent);
    }

    [Fact]
    public void TerminalSessionLog_bounds_pending_chars_and_still_flushes()
    {
        using var temp = new TestDirectory();
        string logPath;
        long dropped;
        // Tiny budget so a single burst immediately exercises the non-blocking drop path.
        using (var log = TerminalSessionLog.Create("burst-host", temp.Path, maxPendingChars: 2048))
        {
            logPath = log.Path;
            var payload = new string('a', 1500) + "\r\n";
            for (var i = 0; i < 64; i++)
                log.Write(payload);

            log.Flush();
            dropped = log.DroppedChunkCount;
        }

        var content = File.ReadAllText(logPath);
        Assert.True(dropped > 0, "Expected excess chunks beyond maxPendingChars to be dropped.");
        Assert.Contains("output chunks omitted due to backlog", content);
        Assert.Contains("# session log ended", content);
    }
}
