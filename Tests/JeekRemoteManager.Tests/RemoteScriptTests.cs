using System.Text;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class RemoteScriptTests
{
    [Fact]
    public void Interactive_shell_payload_monitor_withholds_split_exit_marker_prefix()
    {
        var payload = InteractiveShellPayloadRunner.Build("echo hi");
        var monitor = new InteractiveShellPayloadMonitor(payload);

        var markerPrefix = payload.ExitMarkerPrefix;
        var splitAt = markerPrefix.Length / 2;
        var part1 = $"{payload.ReadyMarker}\n{payload.BeginMarker}\nhello\n{markerPrefix[..splitAt]}";
        var part2 = $"{markerPrefix[splitAt..]}0\n";

        var display1 = Encoding.UTF8.GetString(monitor.Append(Encoding.UTF8.GetBytes(part1)));
        var display2 = Encoding.UTF8.GetString(monitor.Append(Encoding.UTF8.GetBytes(part2)));

        Assert.Contains("hello", display1, StringComparison.Ordinal);
        Assert.DoesNotContain(markerPrefix[..splitAt], display1, StringComparison.Ordinal);
        Assert.DoesNotContain(markerPrefix, display1 + display2, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractiveShellPayload_propagates_base64_and_gzip_errors_on_single_line()
    {
        var payload = InteractiveShellPayloadRunner.Build("echo ok\n", "AUDIT");
        var firstLine = payload.ExecuteCommand.Split('\n')[0];

        Assert.Contains("base64 -d <<'__JRM_PAYLOAD_AUDIT__' || printf 'bad-base64'", firstLine, StringComparison.Ordinal);
        Assert.Contains("gzip -dc || printf '\\nexit 125\\n'", firstLine, StringComparison.Ordinal);
        Assert.Contains("__jrm_status=$?", firstLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Remote_script_validation_rejects_non_finite_numbers_and_reserved_windows_names()
    {
        using var temp = new TestDirectory();
        var root = temp.Path;
        var store = new RemoteScriptStore(root, Path.Combine(root, "builtin"));
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveSuite("CON", [], new Dictionary<string, string>()));
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveSuite("suite.", [], new Dictionary<string, string>()));
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveSuite("ok", [], new Dictionary<string, string> { ["NUL.sh"] = "echo hi" }));
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveSuite("nan-suite",
                [new RemoteScriptParameter { Name = "COUNT", Type = RemoteScriptParameterType.Number, DefaultValue = "NaN" }],
                new Dictionary<string, string>()));

        var (suite, _) = store.SaveSuite(
            "num-suite",
            [new RemoteScriptParameter { Name = "COUNT", Type = RemoteScriptParameterType.Number, DefaultValue = "10" }],
            new Dictionary<string, string> { ["run.sh"] = "echo $COUNT" });

        var binding = new ConnectionScriptBinding
        {
            Name = suite.RelativePath,
            Params = [new ConnectionScriptParameterValue { Name = "COUNT", Value = "Infinity" }],
        };
        Assert.NotEmpty(RemoteScriptLauncher.ValidateBinding(suite, binding));
    }
}
