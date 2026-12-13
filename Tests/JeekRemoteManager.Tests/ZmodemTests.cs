using System.Text;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class ZmodemTests
{
    [Fact]
    public void Zmodem_file_info_round_trips_octal_mtime_and_guards_out_of_range()
    {
        var timestamp = new DateTime(2025, 4, 15, 12, 30, 45, DateTimeKind.Utc);
        var built = ZmodemFileInfo.Build("report.txt", 1234, timestamp);
        var parsed = ZmodemFileInfo.Parse(built);

        Assert.Equal("report.txt", parsed.FileName);
        Assert.Equal(1234, parsed.Size);
        Assert.Equal(new DateTimeOffset(timestamp), parsed.ModifiedAt);

        // Out-of-range octal timestamp must not throw.
        var huge = Encoding.ASCII.GetBytes("huge.bin\010 7777777777777777777 100644\0");
        var hugeParsed = ZmodemFileInfo.Parse(huge);
        Assert.Equal("huge.bin", hugeParsed.FileName);
        Assert.Null(hugeParsed.ModifiedAt);
    }

    [Fact]
    public async Task Zmodem_transfers_zero_byte_file_and_receiver_does_not_send_oo()
    {
        using var temp = new TestDirectory();
        var root = temp.Path;
        var srcFile = Path.Combine(root, "empty.txt");
        var destDir = Path.Combine(root, "out");
        File.WriteAllBytes(srcFile, []);

        var senderToReceiver = new ZmodemByteQueue();
        var receiverToSender = new ZmodemByteQueue();
        var receiverWrites = new MemoryStream();

        var sender = new ZmodemSession(
            (bytes, _) => { senderToReceiver.Append(bytes); return Task.CompletedTask; },
            ct => receiverToSender.ReadByteAsync(ct));
        var receiver = new ZmodemSession(
            (bytes, _) =>
            {
                receiverWrites.Write(bytes, 0, bytes.Length);
                receiverToSender.Append(bytes);
                return Task.CompletedTask;
            },
            ct => senderToReceiver.ReadByteAsync(ct));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var receiveTask = receiver.ReceiveAsync(destDir, cts.Token);
        var sendTask = sender.SendAsync([srcFile], cts.Token);

        var received = await receiveTask;
        var sent = await sendTask;

        Assert.Single(sent.Files);
        Assert.Single(received.Files);
        Assert.Empty(File.ReadAllBytes(received.Files[0]));

        var receiverRaw = Encoding.ASCII.GetString(receiverWrites.ToArray());
        Assert.DoesNotContain("OO", receiverRaw, StringComparison.Ordinal);
    }

    [Fact]
    public void ZmodemTriggerDetector_byte_array_fast_path_avoids_copy_for_normal_output()
    {
        var detector = new ZmodemTriggerDetector();
        var packet = Encoding.UTF8.GetBytes("ordinary terminal output\r\n");
        var detection = detector.Append(packet, out var display);

        Assert.Null(detection);
        Assert.Same(packet, display);
        Assert.False(detector.HasPendingBytes);
    }
}
