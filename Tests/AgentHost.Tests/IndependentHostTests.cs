using System.Text.Json.Nodes;
using System.Threading.Channels;
using JeekTools;
using JeekTools.Agents;
using JeekTools.Agents.Windows;
using JeekTools.Mcp;

namespace AgentHost.Tests;

public class IndependentHostTests
{
    [Fact]
    public async Task GeneratedWorkspaceRoutesToolCallsToItsHost()
    {
        var app = new McpApplicationIdentity("Sample" + Guid.NewGuid().ToString("N"), "Sample", "sample");
        var root = Directory.CreateTempSubdirectory();
        static JsonArray Tools() => [new JsonObject { ["name"] = "increment", ["description"] = "Add one",
            ["inputSchema"] = new JsonObject { ["type"] = "object" } }];
        var host = new McpHost(new()
        {
            ServerName = app.ServerName, ServerTitle = app.DisplayName, RegisterStandardTools = false,
            DefaultPort = 0, PipeName = app.PipeName(null), ToolListProvider = Tools
        });
        var count = 0;
        host.AddTool("increment", _ => Task.FromResult(McpHost.ToolText((++count).ToString())));
        host.Start();
        try
        {
            var server = new McpServerDefinition(app.ServerName, new(app.AdapterPath, ["--no-launch"]));
            var workspace = new McpConfigManager(app.ApplicationId).EnsureWorkspace(root.FullName,
                new AgentWorkspaceContent("demo", "Use increment", server));
            var config = JsonNode.Parse(File.ReadAllText(Path.Combine(workspace, ".mcp.json")))!;
            var entry = config["mcpServers"]![app.ServerName]!;
            Assert.Equal(app.AdapterPath, entry["command"]!.GetValue<string>());
            var options = McpAdapterOptions.Parse(entry["args"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray(),
                app, Tools);
            Assert.Equal(host.PipeName, Assert.Single(options.PipeNames));
            using var input = new Input();
            using var output = new Output();
            var run = McpStdioAdapter.RunAsync(options, input, output);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await input.Lines.Writer.WriteAsync("""
                    {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"increment","arguments":{}}}
                    """);
                var reply = JsonNode.Parse(await output.Lines.Reader.ReadAsync(timeout.Token))!;
                Assert.Equal("1", reply["result"]!["content"]![0]!["text"]!.GetValue<string>());
                Assert.Equal(1, count);
            }
            finally
            {
                input.Lines.Writer.Complete();
                await run.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var runtime = WindowsAgents.Create(new IsolatedProbe { Protocols = ["claude"] });
            var plan = await runtime.PlanAsync(new("claude", AgentLaunchMode.Desktop, workspace, server));
            Assert.Equal("claude://code/new?folder=" + Uri.EscapeDataString(workspace), plan!.LauncherUri!.AbsoluteUri);
        }
        finally
        {
            host.Stop();
            root.Delete(true);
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
