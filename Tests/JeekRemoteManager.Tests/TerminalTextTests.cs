using JeekTools.Agents.Windows.Terminal;
using System.Text;
using System.IO.Compression;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public class TerminalTextTests
{
    private static readonly Encoding Gbk = TerminalEncoding.Resolve("GBK");

    [Theory]
    [InlineData("cp936", "GBK")]
    [InlineData("gb2312", "GBK")]
    [InlineData("sjis", "Shift-JIS")]
    [InlineData("", "UTF-8")]
    [InlineData("nonsense", "UTF-8")]
    public void Encoding_names_normalize(string input, string expected) =>
        Assert.Equal(expected, TerminalEncoding.Normalize(input));

    [Fact]
    public void Decoder_reassembles_a_character_split_across_packets()
    {
        var bytes = Gbk.GetBytes("中文");
        var decoder = new TerminalStreamDecoder(Gbk);

        var text = decoder.Decode(bytes.AsSpan(0, 3)) + decoder.Decode(bytes.AsSpan(3));

        Assert.Equal("中文", text);
    }

    [Fact]
    public void Input_is_reencoded_to_the_session_encoding()
    {
        var utf8 = Encoding.UTF8.GetBytes("中文");

        Assert.Equal(Gbk.GetBytes("中文"), new TerminalInputEncoder(Gbk).Encode(utf8));
        Assert.Equal(utf8, new TerminalInputEncoder(TerminalEncoding.Utf8).Encode(utf8));
    }

    [Fact]
    public void Script_payload_uses_the_session_encoding_before_compression()
    {
        const string script = "printf '%s' '中文'\r\n";
        foreach (var name in new[] { "UTF-8", "GBK", "GB18030", "Big5" })
        {
            var encoding = TerminalEncoding.Resolve(name);
            var payload = InteractiveShellPayloadRunner.Build(script, encoding: encoding);
            var encoded = string.Concat(payload.ExecuteCommand.Split('\n').Skip(1)
                .TakeWhile(line => line != payload.PayloadDelimiter));
            using var input = new MemoryStream(Convert.FromBase64String(encoded));
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);

            Assert.Equal(encoding.GetBytes("printf '%s' '中文'\n"), output.ToArray());
            Assert.Equal(encoded, InteractiveShellPayloadRunner.EncodePayloadForShell(script, encoding));
        }
    }

    [Fact]
    public async Task Script_output_decodes_and_redisplays_in_the_session_encoding()
    {
        var payload = InteractiveShellPayloadRunner.Build("echo probe\n", "encodingtest");
        var monitor = new InteractiveShellPayloadMonitor(payload, Gbk);
        monitor.Append(Gbk.GetBytes("\n" + payload.BeginMarker + "\n"));

        var display = monitor.Append(Gbk.GetBytes("你好\n" + payload.ExitMarkerPrefix + "0\n"));
        var result = await monitor.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("你好", result.Output);
        Assert.Contains("你好", Gbk.GetString(display));
    }

    [Fact]
    public void Login_menu_capture_follows_the_session_encoding()
    {
        var capture = new LoginMenuOutputCapture();
        capture.SetEncoding(Gbk);
        var bytes = Gbk.GetBytes("1) 生产服务器");

        capture.Append(bytes.AsSpan(0, 5));
        capture.Append(bytes.AsSpan(5));

        Assert.Equal("1) 生产服务器", capture.Snapshot());
    }

    [Fact]
    public void Stripper_keeps_readable_text_only()
    {
        var stripper = new AnsiTextStripper();

        var text = stripper.Strip("\u001b]0;title\u0007\u001b[1;32mgreen\u001b[0m plain\r\n")
                   + stripper.Strip("split \u001b[3")
                   + stripper.Strip("1mred\u001b[0m\r\n")
                   + stripper.Strip("10%\r100%\r\n\u001b(Bdone\u0008!\r\n");

        Assert.Equal("green plain\nsplit red\n10%100%\ndone!\n", text);
    }

    [Fact]
    public async Task Concurrent_transcripts_with_the_same_name_get_distinct_files()
    {
        var folder = Directory.CreateTempSubdirectory("jrm-transcripts-");
        try
        {
            var paths = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            {
                using var log = TerminalSessionLog.Create("server", folder.FullName);
                log.Write($"session {i}\n");
                return log.Path;
            })));
            Assert.Equal(paths.Length, paths.Distinct().Count());
            Assert.All(paths, path => Assert.Contains("# session log ended", File.ReadAllText(path)));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Stripper_handles_osc_terminated_by_string_terminator()
    {
        var stripper = new AnsiTextStripper();

        Assert.Equal("after", stripper.Strip("\u001b]8;;http://x\u001b\\after"));
        Assert.Equal("before", stripper.Strip("before\u0098hidden"));
        Assert.Equal("after", stripper.Strip("still hidden\u009cafter"));
    }

    [Fact]
    public void Terminal_dim_color_filter_preserves_private_and_colon_csi_and_handles_sequential_sgr()
    {
        var filter = new TerminalDimColorFilter();

        var privateCsi = Encoding.UTF8.GetBytes("\u001b[>4;2m\u001b[?25h");
        Assert.Equal("\u001b[>4;2m\u001b[?25h", Encoding.UTF8.GetString(filter.Process(privateCsi)));

        var colonSgr = Encoding.UTF8.GetBytes("\u001b[38:2::10:20:30m");
        Assert.Equal("\u001b[38:2::10:20:30m", Encoding.UTF8.GetString(filter.Process(colonSgr)));

        // 0;2 resets then sets dim -> soft gray applied.
        var resetThenDim = Encoding.UTF8.GetString(filter.Process(Encoding.UTF8.GetBytes("\u001b[0;2m")));
        Assert.Contains("38;2;168;168;168", resetThenDim, StringComparison.Ordinal);

        // 2;0 sets dim then resets -> ends with reset and no trailing dim gray.
        var dimThenReset = Encoding.UTF8.GetString(filter.Process(Encoding.UTF8.GetBytes("\u001b[2;0m")));
        Assert.DoesNotContain("38;2;168;168;168", dimThenReset, StringComparison.Ordinal);
        Assert.Equal("\u001b[0m", dimThenReset);

        // 2;22 sets dim then cancels dim -> no dim gray.
        var dimThenNormal = Encoding.UTF8.GetString(filter.Process(Encoding.UTF8.GetBytes("\u001b[2;22m")));
        Assert.DoesNotContain("38;2;168;168;168", dimThenNormal, StringComparison.Ordinal);
    }

    [Fact]
    public void Terminal_dim_color_filter_preserves_explicit_color_across_consecutive_sgr_sequences()
    {
        var filter = new TerminalDimColorFilter();
        var part1 = Encoding.ASCII.GetString(filter.Process(Encoding.ASCII.GetBytes("\u001b[31m")));
        var part2 = Encoding.ASCII.GetString(filter.Process(Encoding.ASCII.GetBytes("\u001b[2mhello")));
        var part3 = Encoding.ASCII.GetString(filter.Process(Encoding.ASCII.GetBytes("\u001b[22m")));

        Assert.Equal("\u001b[31m", part1);
        Assert.DoesNotContain("38;2;168;168;168", part2, StringComparison.Ordinal);
        Assert.Contains("hello", part2, StringComparison.Ordinal);
        Assert.DoesNotContain("39", part3, StringComparison.Ordinal);

        // After reset, dim on default foreground injects soft gray again.
        var afterReset = Encoding.ASCII.GetString(filter.Process(Encoding.ASCII.GetBytes("\u001b[0m\u001b[2mdim")));
        Assert.Contains("38;2;168;168;168", afterReset, StringComparison.Ordinal);
    }

    [Fact]
    public void Ansi_text_stripper_recovers_from_aborted_csi_and_double_escape()
    {
        var stripper = new AnsiTextStripper();
        Assert.Equal("hello", stripper.Strip("\u001b[1\u001b]0;title\u0007hello"));
        Assert.Equal("world", stripper.Strip("\u001b\u001b[31mworld"));
    }

    [Fact]
    public void AnsiTextStripper_strip_once_preserves_lone_cr_as_newline_when_requested()
    {
        var input = "\u001b]0;title\u0007\u001b[1;33m1: alpha\u001b[0m\r2: beta\r\n3: gamma\r";
        var cleaned = AnsiTextStripper.StripOnce(input, loneCarriageReturnAsNewline: true);
        Assert.Equal("1: alpha\n2: beta\n3: gamma\n", cleaned);
    }
}
