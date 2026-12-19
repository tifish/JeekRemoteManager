using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Mcp;

namespace JeekRemoteManager.Tests;

public sealed class McpTransportTests
{
    [Fact]
    public async Task McpHost_without_standard_tools_rejects_debug_tools_and_handles_slow_disconnect()
    {
        var pipeName = "JeekRemoteManager.Test." + Guid.NewGuid().ToString("N");
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "test-product",
            ServerTitle = "Test Product",
            RegisterStandardTools = false,
            PipeName = pipeName,
            DefaultPort = 0,
        });
        host.AddTool("ping_custom", _ => Task.FromResult(McpHost.ToolText("pong")));
        host.AddTool("slow_ignore_cancel", async (_, _) =>
        {
            slowStarted.TrySetResult();
            await releaseSlow.Task.ConfigureAwait(false);
            return McpHost.ToolText("late");
        });

        host.Start();
        try
        {
            await using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await client.ConnectAsync(5000);
                using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                await using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                async Task<JsonObject> CallAsync(int id, string name)
                {
                    var req = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["method"] = "tools/call",
                        ["params"] = new JsonObject { ["name"] = name, ["arguments"] = new JsonObject() },
                    };
                    await writer.WriteLineAsync(req.ToJsonString());
                    var line = await reader.ReadLineAsync();
                    Assert.NotNull(line);
                    return JsonNode.Parse(line)!.AsObject();
                }

                var okResp = await CallAsync(1, "ping_custom");
                Assert.Equal("pong", okResp["result"]?["content"]?[0]?["text"]?.GetValue<string>());
                Assert.Null(okResp["result"]?["isError"]);

                var nextId = 2;
                foreach (var blocked in new[] { "describe", "get_value", "set_value", "invoke", "list_members", "read_logs" })
                {
                    var resp = await CallAsync(nextId++, blocked);
                    Assert.True(resp["result"]?["isError"]?.GetValue<bool>() == true, $"{blocked} should be rejected");
                    Assert.Contains("Unknown tool", resp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "");
                }

                // Trigger a slow handler that ignores cancellation, then immediately drop the pipe.
                var slowReq = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 99,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = "slow_ignore_cancel", ["arguments"] = new JsonObject() },
                };
                await writer.WriteLineAsync(slowReq.ToJsonString());
                await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Wait past the 2-second server teardown window, then release the slow handler.
            await Task.Delay(2300);
            releaseSlow.TrySetResult();
            await Task.Delay(100);
        }
        finally
        {
            releaseSlow.TrySetResult();
            host.Stop();
        }
    }

    [Fact]
    public async Task McpPipeServer_releases_request_id_before_reply_and_preserves_inflight_on_duplicate()
    {
        var pipeName = "JeekRemoteManager.Test.PipeRace." + Guid.NewGuid().ToString("N");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var host = new McpHost(new McpHostOptions
        {
            ServerName = "test-pipe-race",
            ServerTitle = "Test Pipe Race",
            RegisterStandardTools = false,
            PipeName = pipeName,
            DefaultPort = 0,
        });
        host.AddTool("echo_fast", _ => Task.FromResult(McpHost.ToolText("ok")));
        host.AddTool("wait_cancel", async (_, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                return McpHost.ToolText("unexpected");
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        });

        host.Start();
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            async Task<JsonObject> SendAndReadAsync(JsonObject message)
            {
                await writer.WriteLineAsync(message.ToJsonString());
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(line);
                return JsonNode.Parse(line)!.AsObject();
            }

            // Rapidly reusing the same JSON-RPC id sequentially must never collide with server teardown.
            for (var i = 0; i < 20; i++)
            {
                var resp = await SendAndReadAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 7,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = "echo_fast", ["arguments"] = new JsonObject() },
                });
                Assert.Null(resp["error"]);
                Assert.Equal("ok", resp["result"]?["content"]?[0]?["text"]?.GetValue<string>());
            }

            // Start an in-flight request with id = 42, then send two duplicate id = 42 requests.
            // Both duplicates must fail, and the original request must remain registered and cancellable.
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 42,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "wait_cancel", ["arguments"] = new JsonObject() },
            }.ToJsonString());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var dupResp = await SendAndReadAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 42,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = "echo_fast", ["arguments"] = new JsonObject() },
                });
                Assert.NotNull(dupResp["error"]);
                Assert.Contains("already running", dupResp["error"]?["message"]?.GetValue<string>() ?? "");
            }

            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/cancelled",
                ["params"] = new JsonObject { ["requestId"] = 42 },
            }.ToJsonString());

            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(cancelLine);

            // Once the cancelled request finishes, id = 42 can be reused immediately.
            var reusedResp = await SendAndReadAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 42,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "echo_fast", ["arguments"] = new JsonObject() },
            });
            Assert.Null(reusedResp["error"]);
            Assert.Equal("ok", reusedResp["result"]?["content"]?[0]?["text"]?.GetValue<string>());
        }
        finally
        {
            host.Stop();
        }
    }
}
