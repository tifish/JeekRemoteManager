using System.Text.Json.Nodes;
using System.Threading.Channels;
using JeekRemoteManager.Services;
using JeekTools.Mcp;
using Microsoft.Win32;

namespace JeekRemoteManager.Tests;

public class McpAdapterTests
{
    private readonly McpApplicationIdentity _app = new("Test" + Guid.NewGuid().ToString("N"), "Demo", "demo");

    [Fact]
    public void JrmIdentityMatchesExistingInstall()
    {
        var app = JrmMcpIdentity.App;
        Assert.Equal("2334bad7c64b", McpApplicationIdentity.InstanceId(@"C:\Sample\other\..\bin\"));
        Assert.Equal("JeekRemoteManager.Mcp", app.PipeName("release"));
        Assert.Equal("JeekRemoteManager.Mcp.2334bad7c64b", app.PipeName("2334bad7c64b"));
        Assert.Equal(@"Software\JeekRemoteManager\Mcp\Instances", app.RegistryBasePath);
        Assert.Equal("JeekRemoteManager.McpAdapter.Install", app.InstallMutexName);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe"), app.AdapterPath);
    }

    [Fact]
    public void ExplicitRoutesNeverFallBackToRelease()
    {
        var side = _app with { ApplicationFileName = Path.GetFileName(typeof(McpAdapterTests).Assembly.Location) };
        var debug = McpAdapterOptions.Parse(["--surface", "debug", "--app", @"C:\Sample\bin\App.exe"], side, () => []);
        Assert.False(debug.AutoLaunch);
        Assert.Equal(side.PipeBaseName + ".2334bad7c64b", Assert.Single(debug.PipeNames));
        var product = McpAdapterOptions.Parse(["--instance", "0123456789ab"], side, () => []);
        Assert.True(product.AutoLaunch);
        Assert.Equal(side.PipeBaseName + ".0123456789ab", Assert.Single(product.PipeNames));
        Assert.Throws<ArgumentException>(() => McpAdapterOptions.Parse(["--instance", " "], side, () => []));
        Assert.Throws<ArgumentException>(() => McpAdapterOptions.Parse(["--app"], side, () => []));
        Assert.Throws<ArgumentException>(() => McpAdapterOptions.Parse(
            ["--app", @"C:\Sample\App.exe", "--instance", "release"], side, () => []));
    }

    [Fact]
    public void IsolatedRegistryRejectsStaleDebugRoute()
    {
        var registry = new McpAdapterRegistry(_app);
        var exe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(exe)!;
        var id = McpApplicationIdentity.InstanceId(dir);
        var entry = new McpRegisteredInstance(id, exe, _app.PipeName(id), _app.PipeName(id), true, dir);
        try
        {
            registry.WriteInstance(entry);
            Assert.True(registry.TryReadInstance(id, out var actual));
            Assert.Equal(entry, actual);
            Assert.Equal(exe, McpAdapterOptions.Parse(["--instance", id], _app, () => []).AppPath);
            registry.WriteInstance(entry with { ProductPipeName = _app.PipeBaseName });
            Assert.Equal(entry.ProductPipeName,
                Assert.Single(McpAdapterOptions.Parse(["--instance", id], _app, () => []).PipeNames));
            registry.WriteInstance(entry with { IsDebugBuild = false });
            Assert.False(registry.TryReadInstance(id, out _));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + _app.ApplicationId, false);
        }
    }

    [Theory]
    [InlineData("{}", "default", "tab")]
    [InlineData("""{"connection":"other"}""", "other", null)]
    [InlineData("""{"session":"other"}""", "default", "other")]
    public void CallerTargetsTakePriority(string json, string connection, string? session)
    {
        var options = JrmMcpIdentity.CreateOptions(["--connection", "default", "--session", "tab"]);
        var args = JsonNode.Parse(json)!;
        options.ApplyDefaultArguments!(new JsonObject { ["params"] = new JsonObject { ["arguments"] = args } });
        Assert.Equal(connection, args["connection"]?.GetValue<string>());
        Assert.Equal(session, args["session"]?.GetValue<string>());
    }

    [Fact]
    public async Task OfflineDiscoveryDoesNotLaunchGui()
    {
        var launches = 0;
        var options = McpAdapterOptions.Parse([], _app, () => [new JsonObject { ["name"] = "hello" }]) with
        {
            Launcher = _ => { launches++; throw new InvalidOperationException("Offline"); }
        };
        using var input = new Input();
        using var output = new Output();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = McpStdioAdapter.RunAsync(options, input, output);
        async Task<JsonNode> Request(string method)
        {
            await input.Lines.Writer.WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method }.ToJsonString());
            var line = await output.Lines.Reader.ReadAsync(timeout.Token);
            return JsonNode.Parse(line)!["result"]!;
        }

        try
        {
            var init = await Request("initialize");
            Assert.Equal("demo", init["serverInfo"]!["name"]!.GetValue<string>());
            Assert.True(init["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
            Assert.Empty((await Request("ping")).AsObject());
            Assert.Equal("hello", (await Request("tools/list"))["tools"]![0]!["name"]!.GetValue<string>());
            Assert.Equal(0, launches);
            Assert.True((await Request("tools/call"))["isError"]!.GetValue<bool>());
            Assert.Equal(1, launches);
        }
        finally
        {
            input.Lines.Writer.Complete();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class Input : TextReader
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
        public override async Task<string?> ReadLineAsync() =>
            await Lines.Reader.WaitToReadAsync() ? await Lines.Reader.ReadAsync() : null;
    }

    private sealed class Output : StringWriter
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
            Lines.Writer.WriteAsync(buffer.ToString(), cancellationToken).AsTask();
    }
}
