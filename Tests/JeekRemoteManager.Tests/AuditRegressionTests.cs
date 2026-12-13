using JeekTools.Agents.Windows.Terminal;
using McpConfigCatalog = JeekTools.Agents.McpConfigCatalog;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;
using JeekTools;

namespace JeekRemoteManager.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void Port_forwarding_parses_bracketed_ipv6_endpoints_in_split_and_compact_forms()
    {
        var specs = SshPortForwarding.Parse(
            "L [::1]:8080 [::1]:5432\n"
            + "L [::1]:8081:[2001:db8::1]:5433\n"
            + "R [::]:9000 [2001:db8::2]:80\n"
            + "D [::1]:1080\n");

        Assert.Equal(4, specs.Count);
        Assert.Equal(new PortForwardSpec('L', "::1", 8080, "::1", 5432), specs[0]);
        Assert.Equal(new PortForwardSpec('L', "::1", 8081, "2001:db8::1", 5433), specs[1]);
        Assert.Equal(new PortForwardSpec('R', "::", 9000, "2001:db8::2", 80), specs[2]);
        Assert.Equal(new PortForwardSpec('D', "::1", 1080, "", 0), specs[3]);
    }

    [Fact]
    public void Login_command_sequence_validates_reuse_directives_without_duplicate()
    {
        Assert.Empty(LoginCommandSequence.Validate("#reuse-enter\n1\n#reuse-leave\nexit"));
        Assert.NotEmpty(LoginCommandSequence.Validate("#reuse-leave\nexit\n#reuse-enter\n1"));
    }

    [Fact]
    public void Login_key_sequence_rejects_non_ascii_letters()
    {
        Assert.True(LoginKeySequence.TryParse("Ctrl+c", out var sequence, out var error));
        Assert.Equal("\u0003", sequence);
        Assert.Equal("", error);
        Assert.False(LoginKeySequence.TryParse("Ctrl+中", out _, out _));
        Assert.False(LoginKeySequence.TryParse("Alt+中", out _, out _));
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

    [Theory]
    [InlineData("-rwxr-xr-x", "755")]
    [InlineData("-rwsr-xr-x", "4755")]
    [InlineData("-rwSr-xr-x", "4655")]
    [InlineData("-rwxr-sr-x", "2755")]
    [InlineData("-rwxr-Sr-x", "2745")]
    [InlineData("drwxrwxrwt", "1777")]
    [InlineData("drwxrwxrwT", "1776")]
    public void File_browser_octal_permissions_handle_special_mode_bits(string symbolic, string expected) =>
        Assert.Equal(expected, FileBrowserViewModel.OctalFromPermissions(symbolic));

    [Theory]
    [InlineData(".", "Unnamed")]
    [InlineData("..", "Unnamed")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("name. ", "name")]
    [InlineData("normal-server", "normal-server")]
    public void Connection_store_sanitize_name_blocks_reserved_and_dot_names(string raw, string expected) =>
        Assert.Equal(expected, ConnectionStore.SanitizeName(raw));

    [Fact]
    public void Connection_store_enumerates_passphrases_and_script_secret_blobs()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-blobs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConnectionStore(root);
            var pw = MasterKeyService.EncryptWithPassword("pw", "login-secret");
            var pp = MasterKeyService.EncryptWithPassword("pw", "key-passphrase");
            var sp = MasterKeyService.EncryptWithPassword("pw", "script-secret");

            store.Save(new Connection
            {
                Name = "srv",
                EncryptedPassword = pw,
                EncryptedPrivateKeyPassphrase = pp,
                ScriptBindings =
                [
                    new ConnectionScriptBinding
                    {
                        Name = "demo",
                        Params =
                        [
                            new ConnectionScriptParameterValue { Name = "PLAIN", Value = "hello" },
                            new ConnectionScriptParameterValue { Name = "TOKEN", Value = sp },
                        ],
                    },
                ],
            }, root);

            var blobs = store.EnumerateStoredPasswordBlobs().ToHashSet(StringComparer.Ordinal);
            Assert.Contains(pw, blobs);
            Assert.Contains(pp, blobs);
            Assert.Contains(sp, blobs);
            Assert.DoesNotContain("hello", blobs);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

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

    [Fact]
    public void TerminalSessionOutputBuffer_isolates_dropped_bytes_across_generations()
    {
        var buffer = new TerminalSessionOutputBuffer();
        var chunk = new byte[1024 * 1024];
        // Flood generation 1 past MaxPendingBytes.
        for (var i = 0; i < 20; i++)
            buffer.Append(chunk, generation: 1);
        Assert.True(buffer.DroppedByteCount > 0);

        // Moving to generation 2 clears stale generation-1 dropped telemetry and does not
        // count dropped generation-1 chunks as generation-2 loss.
        buffer.Append(chunk, generation: 2);
        Assert.Equal(0, buffer.TakeDroppedByteCount());
    }

    [Fact]
    public void AgentProjectLink_rejects_malformed_json_and_unterminated_markdown_block()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jrm-audit-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var mcpPath = Path.Combine(dir, ".mcp.json");
            File.WriteAllText(mcpPath, "{ broken json");
            Assert.Throws<InvalidOperationException>(() =>
                AgentProjectLink.WriteApplicationInto(dir, [".mcp.json"]));
            Assert.Equal("{ broken json", File.ReadAllText(mcpPath));

            File.Delete(mcpPath);
            var agentsPath = Path.Combine(dir, "AGENTS.md");
            var brokenMarkdown = "Header\n<!-- BEGIN JeekRemoteManager link: application -->\nUser tail that must survive\n";
            File.WriteAllText(agentsPath, brokenMarkdown);
            Assert.Throws<InvalidOperationException>(() =>
                AgentProjectLink.WriteApplicationInto(dir, [".mcp.json"]));
            Assert.Equal(brokenMarkdown, File.ReadAllText(agentsPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublicKeyInstaller_ensures_trailing_newline_before_appending()
    {
        var payload = PublicKeyInstaller.BuildTerminalPayload("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITest user@host");
        Assert.Contains("tail -c 1 \"$HOME/.ssh/authorized_keys\"", payload, StringComparison.Ordinal);
        Assert.Contains("printf '\\n' >> \"$HOME/.ssh/authorized_keys\"", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void FinalShellImporter_recursively_imports_root_and_nested_folders()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-audit-fs-" + Guid.NewGuid().ToString("N"));
        var connDir = Path.Combine(root, "finalshell");
        var storeDir = Path.Combine(root, "store");
        Directory.CreateDirectory(Path.Combine(connDir, "grp1", "sub1"));
        try
        {
            File.WriteAllText(
                Path.Combine(connDir, "root_connect_config.json"),
                """{"conection_type":100,"name":"RootBox","host":"10.0.0.1","port":22,"user_name":"root"}""");
            File.WriteAllText(Path.Combine(connDir, "grp1", "folder.json"), """{"name":"Prod"}""");
            File.WriteAllText(Path.Combine(connDir, "grp1", "sub1", "folder.json"), """{"name":"EU"}""");
            File.WriteAllText(
                Path.Combine(connDir, "grp1", "sub1", "eu_connect_config.json"),
                """{"conection_type":100,"name":"EuBox","host":"10.0.0.2","port":22,"user_name":"ubuntu"}""");

            var store = new ConnectionStore(storeDir);
            var result = new FinalShellImporter(store).Import(connDir);
            Assert.Equal(2, result.Imported);
            Assert.Equal(2, result.Folders);
            Assert.True(File.Exists(Path.Combine(storeDir, "RootBox" + ConnectionStore.FileExtension)));
            Assert.True(File.Exists(Path.Combine(storeDir, "Prod", "EU", "EuBox" + ConnectionStore.FileExtension)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BastionLanding_detects_traditional_chinese_auth_prompts()
    {
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("請輸入二次驗證碼：\n驗證碼："));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("請輸入動態口令:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("密碼："));
    }

    [Fact]
    public void BastionLoginProfileStore_backs_up_corrupted_file_on_reload()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-audit-bastion-" + Guid.NewGuid().ToString("N"));
        var connectionsDir = Path.Combine(root, "Connections");
        Directory.CreateDirectory(connectionsDir);
        try
        {
            var templatePath = Path.Combine(root, "bastion-login-templates.json");
            File.WriteAllText(templatePath, "{ invalid json");

            var store = new BastionLoginProfileStore(connectionsDir);
            Assert.Empty(store.Profiles);
            Assert.True(File.Exists(templatePath + ".bak"));
            Assert.Equal("{ invalid json", File.ReadAllText(templatePath + ".bak"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FileBrowserViewModel_sanitizes_invalid_local_file_names()
    {
        Assert.Equal("a_b_c", FileBrowserViewModel.SanitizeLocalFileName("a:b*c"));
        Assert.Equal("_", FileBrowserViewModel.SanitizeLocalFileName(".."));
        Assert.Equal("_con.txt", FileBrowserViewModel.SanitizeLocalFileName("con.txt"));
        Assert.Equal(
            Path.Combine("dir_1", "file_name.txt"),
            FileBrowserViewModel.SanitizeLocalRelativePath("dir:1/file?name.txt"));
    }

    [Fact]
    public void SettingsService_normalizes_ide_run_mode_to_cli()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-audit-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var machinePath = Path.Combine(root, "machine.json");
            var roamingPath = Path.Combine(root, "roaming.json");
            File.WriteAllText(machinePath, """{"AiRunMode":3,"AiGrokRunMode":3}""");
            File.WriteAllText(roamingPath, "{}");

            var service = new SettingsService(machinePath, roamingPath);
            Assert.Equal(AgentCliRunMode.Cli, service.Settings.AiRunMode);
            Assert.Equal(AgentCliRunMode.Cli, service.Settings.AiGrokRunMode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Duplicated_tab_mcp_configs_pin_both_connection_and_session()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-audit-session-pin-" + Guid.NewGuid().ToString("N"));
        var connectionsRoot = Path.Combine(root, "Connections");
        var workspacesRoot = Path.Combine(root, "Workspaces");
        var projectDir = Path.Combine(root, "Project");
        Directory.CreateDirectory(Path.Combine(connectionsRoot, "vps"));
        Directory.CreateDirectory(projectDir);
        try
        {
            var sourcePath = Path.Combine(connectionsRoot, "vps", "bwg.json");
            var connection = new Connection { Name = "bwg", Host = "10.0.0.1", Username = "root" };

            var ws1 = AgentCliWorkspace.Ensure(connectionsRoot, sourcePath, connection, sessionNumber: 1, workspaceRoot: workspacesRoot);
            var mcp1 = File.ReadAllText(Path.Combine(ws1, ".mcp.json"));
            Assert.Contains("\"--connection\"", mcp1, StringComparison.Ordinal);
            Assert.DoesNotContain("\"--session\"", mcp1, StringComparison.Ordinal);

            var ws2 = AgentCliWorkspace.Ensure(connectionsRoot, sourcePath, connection, sessionNumber: 2, workspaceRoot: workspacesRoot);
            var mcp2 = File.ReadAllText(Path.Combine(ws2, ".mcp.json"));
            Assert.Contains("\"--connection\"", mcp2, StringComparison.Ordinal);
            Assert.Contains("\"vps/bwg\"", mcp2, StringComparison.Ordinal);
            Assert.Contains("\"--session\"", mcp2, StringComparison.Ordinal);
            Assert.Contains("\"vps/bwg (2)\"", mcp2, StringComparison.Ordinal);

            var link2 = AgentCliWorkspace.BuildLink(connectionsRoot, sourcePath, connection, sessionNumber: 2);
            AgentProjectLink.WriteInto(link2, projectDir, [".mcp.json"]);
            var linkedMcp = File.ReadAllText(Path.Combine(projectDir, ".mcp.json"));
            Assert.Contains("\"--connection\"", linkedMcp, StringComparison.Ordinal);
            Assert.Contains("\"--session\"", linkedMcp, StringComparison.Ordinal);
            Assert.Contains("\"vps/bwg (2)\"", linkedMcp, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Supported_agents_exclude_removed_tools_and_are_sorted_alphabetically()
    {
        var providerLabels = AgentCliCatalog.Discover().Select(p => p.Label).ToArray();
        Assert.Equal(
            [
                "Antigravity",
                "Claude",
                "Codex",
                "DeepSeek Harness",
                "GitHub Copilot",
                "Grok",
                "OpenCode",
                "Pi",
                "T3 Code",
            ],
            providerLabels);

        var configLabels = AgentMcpConfigCatalog.All.Select(t => t.Label).ToArray();
        Assert.Equal(
            configLabels.OrderBy(label => label, StringComparer.OrdinalIgnoreCase).ToArray(),
            configLabels);
        Assert.DoesNotContain(AgentMcpConfigCatalog.All, t =>
            t.RelativePath is ".omp/mcp.json" or ".vscode/mcp.json" or ".zed/settings.json");

        var root = Path.Combine(Path.GetTempPath(), "jrm-agent-cleanup-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".cursor"));
            Directory.CreateDirectory(Path.Combine(root, ".omp"));
            Directory.CreateDirectory(Path.Combine(root, ".vscode"));
            Directory.CreateDirectory(Path.Combine(root, ".zed"));
            File.WriteAllText(Path.Combine(root, ".cursor", "cli.json"), "{}");
            File.WriteAllText(Path.Combine(root, ".omp", "mcp.json"), "{}");
            File.WriteAllText(Path.Combine(root, ".vscode", "mcp.json"), "{}");
            File.WriteAllText(Path.Combine(root, ".zed", "settings.json"), "{}");

            AgentCliWorkspace.WriteProjectMcpConfigs(root, "vps/bwg");

            Assert.False(File.Exists(Path.Combine(root, ".cursor", "cli.json")));
            Assert.True(File.Exists(Path.Combine(root, ".cursor", "mcp.json")));
            Assert.True(File.Exists(Path.Combine(root, ".cursor", "permissions.json")));
            Assert.False(Directory.Exists(Path.Combine(root, ".omp")));
            Assert.False(Directory.Exists(Path.Combine(root, ".vscode")));
            Assert.False(Directory.Exists(Path.Combine(root, ".zed")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Global_application_mcp_writes_direct_adapter_and_preserves_existing_user_configs()
    {
        var globalLabels = AgentMcpConfigCatalog.GlobalAll.Select(t => t.Label).ToArray();
        Assert.Equal(
            globalLabels.OrderBy(label => label, StringComparer.OrdinalIgnoreCase).ToArray(),
            globalLabels);

        var root = Path.Combine(Path.GetTempPath(), "jrm-global-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var customCodexHome = Path.Combine(root, "custom-codex");
            var customPiDir = Path.Combine(root, "custom-pi");
            var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(
                root,
                new Dictionary<string, string?>
                {
                    ["CODEX_HOME"] = customCodexHome,
                    ["PI_CODING_AGENT_DIR"] = customPiDir,
                });

            // Simulate MSIX Claude Desktop package LocalCache.
            var msixClaudeDir = Path.Combine(
                root,
                "AppData",
                "Local",
                "Packages",
                "Claude_pzs8sxrjxfjjc",
                "LocalCache",
                "Roaming",
                "Claude");
            Directory.CreateDirectory(msixClaudeDir);

            // Pre-populate user configs with existing settings that must survive merge and removal.
            Directory.CreateDirectory(customCodexHome);
            File.WriteAllText(Path.Combine(customCodexHome, "config.toml"), "model = \"gpt-5\"\n");
            File.WriteAllText(
                Path.Combine(root, ".claude.json"),
                """{"numStartups": 10, "mcpServers": {"other": {"command": "npx"}}}""");

            var written = AgentProjectLink.WriteGlobalApplication(
                ["antigravity", "claude-code", "claude-desktop", "codex", "copilot", "opencode", "pi"],
                env);
            Assert.Equal(
                ["antigravity", "claude-code", "claude-desktop", "codex", "copilot", "opencode", "pi"],
                written);
            Assert.Equal(written, AgentProjectLink.ListWrittenGlobalApplicationTargetIds(env));

            // Global writes must never create AGENTS.md or the project-relative cmd launcher.
            Assert.False(File.Exists(Path.Combine(root, "AGENTS.md")));
            Assert.False(File.Exists(Path.Combine(root, AgentMcpConfigCatalog.ProjectLauncherFileName)));

            // Claude Desktop MSIX path is selected when package cache exists.
            var msixConfigPath = Path.Combine(msixClaudeDir, "claude_desktop_config.json");
            Assert.True(File.Exists(msixConfigPath));

            // Direct adapter path with no cwd and no --connection pin.
            var claudeJson = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(root, ".claude.json")))!.AsObject();
            Assert.Equal(10, claudeJson["numStartups"]!.GetValue<int>());
            Assert.NotNull(claudeJson["mcpServers"]!["other"]);
            var jrmEntry = claudeJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!.AsObject();
            Assert.Equal(AgentWorkspaceLink.AdapterPath, jrmEntry["command"]!.GetValue<string>());
            Assert.Null(jrmEntry["cwd"]);
            Assert.DoesNotContain("--connection", jrmEntry.ToJsonString(), StringComparison.Ordinal);

            // Codex honors CODEX_HOME, preserves model, and approves tools.
            var codexToml = File.ReadAllText(Path.Combine(customCodexHome, "config.toml"));
            Assert.Contains("model = \"gpt-5\"", codexToml, StringComparison.Ordinal);
            Assert.Contains($"[mcp_servers.{AgentProjectLink.ApplicationMcpServerName}]", codexToml, StringComparison.Ordinal);
            Assert.Contains("default_tools_approval_mode = \"approve\"", codexToml, StringComparison.Ordinal);
            Assert.DoesNotContain("--connection", codexToml, StringComparison.Ordinal);

            // OpenCode uses local command array and permission allow.
            var openCodeJson = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(root, ".config", "opencode", "opencode.json")))!.AsObject();
            Assert.Equal("local", openCodeJson["mcp"]![AgentProjectLink.ApplicationMcpServerName]!["type"]!.GetValue<string>());
            Assert.Equal("allow", openCodeJson["permission"]![$"{AgentProjectLink.ApplicationMcpServerName}_*"]!.GetValue<string>());

            // Copilot includes tools: ["*"].
            var copilotJson = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(root, ".copilot", "mcp-config.json")))!.AsObject();
            Assert.Equal("*", copilotJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["tools"]![0]!.GetValue<string>());

            // Pi honors PI_CODING_AGENT_DIR and writes standard mcpServers.
            var piJson = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(customPiDir, "mcp.json")))!.AsObject();
            Assert.Equal(
                AgentWorkspaceLink.AdapterPath,
                piJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

            // Selective update removes unchecked agents without deleting parent directories.
            AgentProjectLink.WriteGlobalApplication(["codex"], env);
            Assert.Equal(["codex"], AgentProjectLink.ListWrittenGlobalApplicationTargetIds(env));
            Assert.False(File.Exists(msixConfigPath));
            Assert.True(Directory.Exists(msixClaudeDir));

            // Remove all restores user files and leaves no JRM entries.
            AgentProjectLink.RemoveGlobalApplication(env);
            Assert.Empty(AgentProjectLink.ListWrittenGlobalApplicationTargetIds(env));
            var restoredClaude = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(root, ".claude.json")))!.AsObject();
            Assert.Equal(10, restoredClaude["numStartups"]!.GetValue<int>());
            Assert.NotNull(restoredClaude["mcpServers"]!["other"]);
            Assert.Null(restoredClaude["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]);
            var restoredCodex = File.ReadAllText(Path.Combine(customCodexHome, "config.toml"));
            Assert.Contains("model = \"gpt-5\"", restoredCodex, StringComparison.Ordinal);
            Assert.DoesNotContain(AgentProjectLink.ApplicationMcpServerName, restoredCodex, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AgentProjectLink_treats_empty_json_config_as_empty_object_and_rejects_malformed_json()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-empty-json-mcp-" + Guid.NewGuid().ToString("N"));
        var globalRoot = Path.Combine(root, "global");
        var projectDir = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(globalRoot, ".gemini", "config"));
        Directory.CreateDirectory(Path.Combine(globalRoot, ".cursor"));
        Directory.CreateDirectory(projectDir);
        try
        {
            var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(globalRoot);
            var antigravityPath = Path.Combine(globalRoot, ".gemini", "config", "mcp_config.json");
            var grokDesktopPath = Path.Combine(globalRoot, ".cursor", "mcp.json");
            var projectMcpPath = Path.Combine(projectDir, ".mcp.json");

            // Empty 0-byte file, whitespace/BOM-only file, and empty project config.
            File.WriteAllBytes(antigravityPath, []);
            File.WriteAllText(grokDesktopPath, "\uFEFF   \r\n\t  ");
            File.WriteAllBytes(projectMcpPath, []);

            // Listing and removing against empty files must not throw.
            Assert.Empty(AgentProjectLink.ListWrittenGlobalApplicationTargetIds(env));
            AgentProjectLink.RemoveGlobalApplication(env);
            Assert.True(File.Exists(antigravityPath));

            // Global write merges cleanly into empty/whitespace-only JSON files.
            var written = AgentProjectLink.WriteGlobalApplication(["antigravity", "grok-desktop"], env);
            Assert.Equal(["antigravity", "grok-desktop"], written);
            Assert.Equal(["antigravity", "grok-desktop"], AgentProjectLink.ListWrittenGlobalApplicationTargetIds(env));

            var antigravityJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(antigravityPath))!.AsObject();
            Assert.Equal(
                AgentWorkspaceLink.AdapterPath,
                antigravityJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

            var grokDesktopJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(grokDesktopPath))!.AsObject();
            Assert.Equal(
                AgentWorkspaceLink.AdapterPath,
                grokDesktopJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

            // Project write also merges cleanly into an empty JSON config file.
            AgentProjectLink.WriteApplicationInto(projectDir, [".mcp.json"]);
            var projectJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(projectMcpPath))!.AsObject();
            Assert.NotNull(projectJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]);

            // Non-empty malformed JSON must still be rejected rather than overwritten.
            File.WriteAllText(antigravityPath, "{ invalid json");
            var ex = Assert.Throws<InvalidOperationException>(() =>
                AgentProjectLink.WriteGlobalApplication(["antigravity"], env));
            Assert.Contains("is not valid JSON", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AgentProjectLink_global_t3_antigravity_supports_custom_home_default_hash_and_multiple_instances()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-t3-antigravity-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Default SHA-256("antigravity") matches T3 Code's provider folder name.
            Assert.Equal(
                "ac0a3dfd6dddb20962cecff6ee5fe65e19d3923be20e52c5ab52ff877f7e4c32",
                AgentMcpConfigCatalog.DefaultT3AntigravityInstanceHash);

            var t3Target = AgentMcpConfigCatalog.GlobalAll.Single(t => t.Id == "antigravity-t3");

            // When no T3 provider directories exist yet, fall back to the default instance hash.
            var emptyEnv = McpConfigCatalog.GlobalConfigEnvironment.Isolated(root);
            var fallbackPath = Path.Combine(
                root,
                ".t3",
                "userdata",
                "providers",
                "antigravity",
                AgentMcpConfigCatalog.DefaultT3AntigravityInstanceHash,
                "config",
                "mcp_config.json");
            Assert.Equal([fallbackPath], t3Target.ResolvePaths(emptyEnv));

            // Honor T3CODE_HOME and discover both existing instance directories and enabled
            // settings.json Antigravity instances (while ignoring disabled/other drivers and stray folders).
            var customT3Home = Path.Combine(root, "custom-t3");
            var userDataDir = Path.Combine(customT3Home, "userdata");
            var antigravityRoot = Path.Combine(userDataDir, "providers", "antigravity");
            var defaultHash = AgentMcpConfigCatalog.DefaultT3AntigravityInstanceHash;
            var workHash = AgentMcpConfigCatalog.ComputeT3ProviderInstanceHash("antigravity-work");
            var disabledHash = AgentMcpConfigCatalog.ComputeT3ProviderInstanceHash("antigravity-disabled");

            var defaultConfigDir = Path.Combine(antigravityRoot, defaultHash, "config");
            Directory.CreateDirectory(defaultConfigDir);
            Directory.CreateDirectory(Path.Combine(antigravityRoot, "stray-empty-dir"));
            var defaultConfigPath = Path.Combine(defaultConfigDir, "mcp_config.json");
            File.WriteAllText(
                defaultConfigPath,
                """{"mcpServers": {"windows-mcp": {"command": "windows-mcp.exe"}}}""");

            Directory.CreateDirectory(userDataDir);
            File.WriteAllText(
                Path.Combine(userDataDir, "settings.json"),
                """
                {
                  "providerInstances": {
                    "antigravity": { "driver": "antigravity", "enabled": true },
                    "antigravity-work": { "driver": "antigravity", "enabled": true },
                    "antigravity-disabled": { "driver": "antigravity", "enabled": false },
                    "codex": { "driver": "codex", "enabled": true }
                  }
                }
                """);

            var customEnv = McpConfigCatalog.GlobalConfigEnvironment.Isolated(
                root,
                new Dictionary<string, string?> { ["T3CODE_HOME"] = customT3Home });

            var workConfigPath = Path.Combine(antigravityRoot, workHash, "config", "mcp_config.json");
            var disabledConfigPath = Path.Combine(antigravityRoot, disabledHash, "config", "mcp_config.json");
            var expectedPaths = new[] { defaultConfigPath, workConfigPath }
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.Equal(expectedPaths, t3Target.ResolvePaths(customEnv));
            Assert.DoesNotContain(disabledConfigPath, t3Target.ResolvePaths(customEnv));

            // Write installs into every resolved T3 Antigravity instance and preserves existing servers.
            var written = AgentProjectLink.WriteGlobalApplication(["antigravity-t3"], customEnv);
            Assert.Equal(["antigravity-t3"], written);
            Assert.Equal(["antigravity-t3"], AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));
            Assert.False(File.Exists(Path.Combine(root, ".gemini", "config", "mcp_config.json")));

            var defaultJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(defaultConfigPath))!.AsObject();
            Assert.NotNull(defaultJson["mcpServers"]!["windows-mcp"]);
            Assert.Equal(
                AgentWorkspaceLink.AdapterPath,
                defaultJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

            var workJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(workConfigPath))!.AsObject();
            Assert.Equal(
                AgentWorkspaceLink.AdapterPath,
                workJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

            // If one instance loses the entry, detection treats the multi-instance target as incomplete.
            File.Delete(workConfigPath);
            Assert.Empty(AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));

            // Re-writing restores both; removing clears both while preserving windows-mcp and parent folders.
            AgentProjectLink.WriteGlobalApplication(["antigravity-t3"], customEnv);
            Assert.Equal(["antigravity-t3"], AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));

            AgentProjectLink.RemoveGlobalApplication(customEnv);
            Assert.Empty(AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));
            Assert.False(File.Exists(workConfigPath));
            Assert.True(Directory.Exists(Path.GetDirectoryName(workConfigPath)!));

            var restoredDefault = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(defaultConfigPath))!.AsObject();
            Assert.NotNull(restoredDefault["mcpServers"]!["windows-mcp"]);
            Assert.Null(restoredDefault["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Bastion_landing_does_not_misclassify_shell_prompts_containing_auth_words()
    {
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("root@2fa-gateway:~# "));
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("user@otp-server:~$ "));
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("user@footpath:~$ "));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("2nd Password:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("Enter OTP code:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("Enter 2FA token:"));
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
    public void Remote_script_validation_rejects_non_finite_numbers_and_reserved_windows_names()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-script-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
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
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Login_command_sequence_rejects_empty_select_directive()
    {
        var errors = LoginCommandSequence.Validate("#select\n");
        Assert.Contains(errors, e => e.Contains("#select", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_connection_editor_clears_hidden_rdp_dimension_errors_when_fullscreen_enabled()
    {
        var a = new Connection { Type = ConnectionType.Rdp, Name = "a", Host = "10.0.0.1", RdpFullScreen = false, RdpWidth = 1280, RdpHeight = 720 };
        var b = new Connection { Type = ConnectionType.Rdp, Name = "b", Host = "10.0.0.2", RdpFullScreen = false, RdpWidth = 1280, RdpHeight = 720 };
        var vm = MultiConnectionEditorViewModel.FromConnections([a, b]);

        vm.RdpWidthText = "not-a-number";
        Assert.True(vm.HasBlockingValidationErrors);
        Assert.False(vm.CanApply);

        vm.RdpFullScreen = true;
        Assert.False(vm.ShowRdpDimensions);
        Assert.False(vm.HasRdpDimensionsValidationMessage);
        Assert.False(vm.HasBlockingValidationErrors);
        Assert.True(vm.CanApply);
    }

    [Fact]
    public void Connection_store_handles_trailing_slash_rename_invalidates_text_cache_and_guards_corrupt_mfa()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-store-audit-" + Guid.NewGuid().ToString("N"));
        var connectionsRoot = Path.Combine(root, "Connections");
        try
        {
            var store = new ConnectionStore(connectionsRoot);
            var folder = store.CreateFolder(connectionsRoot, "team");
            var renamed = store.RenameFolder(folder + Path.DirectorySeparatorChar, "team-renamed");
            Assert.Equal("team-renamed", Path.GetFileName(renamed));
            Assert.True(Directory.Exists(renamed));

            var conn = new Connection { Type = ConnectionType.Ssh, Name = "srv", Host = "10.0.0.1", Port = 22, Username = "root" };
            var saved = store.Save(conn, renamed);
            // Warm cache via FindById, then overwrite with same byte length and verify cache does not return stale host.
            Assert.Equal("10.0.0.1", store.TryLoadById(conn.ConnectionId)?.Host);
            conn.Host = "10.0.0.2";
            store.SaveInPlace(conn, saved);
            Assert.Equal("10.0.0.2", store.TryLoadById(conn.ConnectionId)?.Host);

            var mfaDir = Path.Combine(root, "SshMfaProfiles");
            Directory.CreateDirectory(mfaDir);
            File.WriteAllText(Path.Combine(mfaDir, "broken.json"), "{ not valid json");
            Assert.True(store.HasAnySshMfaProfiles());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Agent_project_link_tolerates_non_object_mcp_servers_node()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-link-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, ".mcp.json"), """{"mcpServers": []}""");
            Assert.Empty(AgentProjectLink.ListWrittenTargetPaths(root, AgentProjectLink.ApplicationMcpServerName));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Zmodem_transfers_zero_byte_file_and_receiver_does_not_send_oo()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-zmodem-zero-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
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
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Terminal_output_buffer_clears_stale_generation_dropped_bytes_on_drain()
    {
        var buffer = new TerminalSessionOutputBuffer();
        var chunk = new byte[4 * 1024 * 1024];
        for (var i = 0; i < 5; i++)
            buffer.Append(chunk, generation: 1);
        Assert.True(buffer.DroppedByteCount > 0);

        var drained = buffer.Drain(generation: 2);
        Assert.Empty(drained);
        Assert.Equal(0, buffer.TakeDroppedByteCount());
    }

    [Fact]
    public void FinalShell_importer_skips_empty_host_and_trims_host()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-fs-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var src = Path.Combine(root, "src");
            var dest = Path.Combine(root, "dest");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, "blank_connect_config.json"),
                """{"conection_type":100,"host":"   ","port":22,"user_name":"root","name":"empty"}""");
            File.WriteAllText(Path.Combine(src, "valid_connect_config.json"),
                """{"conection_type":100,"host":"  10.0.0.5  ","port":22,"user_name":"root","name":"valid"}""");

            var store = new ConnectionStore(dest);
            var result = new FinalShellImporter(store).Import(src);

            Assert.Equal(1, result.Imported);
            Assert.Equal(1, result.Skipped);
            var loaded = store.TryLoadByTreePath("valid");
            Assert.NotNull(loaded);
            Assert.Equal("10.0.0.5", loaded!.Host);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AgentMcpConfigCatalog_opencode_preserves_non_object_permission_value()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jrm-opencode-perm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "opencode.json");
            File.WriteAllText(configPath, """{"permission":"allow"}""");

            AgentProjectLink.WriteApplicationInto(dir, ["opencode.json"]);

            var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            Assert.Equal("allow", root["permission"]?.GetValue<string>());
            Assert.NotNull(root["mcp"]?["jeek-remote-manager"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MasterKeyService_and_PasswordProtector_handle_empty_and_locked_state()
    {
        Assert.Equal("", MasterKeyService.EncryptWithPassword("pw", ""));

        var savedCurrent = MasterKeyService.Current;
        try
        {
            MasterKeyService.Current = null;
            Assert.Equal("", PasswordProtector.Encrypt("secret"));
        }
        finally
        {
            MasterKeyService.Current = savedCurrent;
        }
    }

    [Fact]
    public void TerminalSessionLog_flushes_synchronously_and_writes_footer_on_dispose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jrm-log-async-" + Guid.NewGuid().ToString("N"));
        try
        {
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
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AnsiTextStripper_strip_once_preserves_lone_cr_as_newline_when_requested()
    {
        var input = "\u001b]0;title\u0007\u001b[1;33m1: alpha\u001b[0m\r2: beta\r\n3: gamma\r";
        var cleaned = AnsiTextStripper.StripOnce(input, loneCarriageReturnAsNewline: true);
        Assert.Equal("1: alpha\n2: beta\n3: gamma\n", cleaned);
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

    [Fact]
    public void InteractiveShellPayload_propagates_base64_and_gzip_errors_on_single_line()
    {
        var payload = InteractiveShellPayloadRunner.Build("echo ok\n", "AUDIT");
        var firstLine = payload.ExecuteCommand.Split('\n')[0];

        Assert.Contains("base64 -d <<'__JRM_PAYLOAD_AUDIT__' || printf 'bad-base64'", firstLine, StringComparison.Ordinal);
        Assert.Contains("gzip -dc || printf '\\nexit 125\\n'", firstLine, StringComparison.Ordinal);
        Assert.Contains("__jrm_status=$?", firstLine, StringComparison.Ordinal);
    }
}
