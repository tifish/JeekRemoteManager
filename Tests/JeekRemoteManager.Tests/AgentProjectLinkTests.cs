using System.Text.Json.Nodes;
using JeekTools.Agents;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class AgentProjectLinkTests : IDisposable
{
    private readonly TestDirectory _project = new();
    public void Dispose() => _project.Dispose();

    private static void AssertSortedAndUnique(IEnumerable<string> labels)
    {
        var actual = labels.ToArray();
        Assert.Distinct(actual, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(actual.Order(StringComparer.OrdinalIgnoreCase), actual);
    }

    [Fact]
    public void AgentProjectLink_rejects_malformed_json_and_unterminated_markdown_block()
    {
        var dir = _project.Path;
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

    [Fact]
    public void Duplicated_tab_mcp_configs_pin_both_connection_and_session()
    {
        var root = _project.Path;
        var connectionsRoot = Path.Combine(root, "Connections");
        var workspacesRoot = Path.Combine(root, "Workspaces");
        var projectDir = Path.Combine(root, "Project");
        Directory.CreateDirectory(Path.Combine(connectionsRoot, "vps"));
        Directory.CreateDirectory(projectDir);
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

    [Fact]
    public void Supported_agents_exclude_removed_tools_and_are_sorted_alphabetically()
    {
        var providers = AgentCliCatalog.Discover();
        AssertSortedAndUnique(providers.Select(p => p.Label));
        Assert.Distinct(providers.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(AgentRegistryConfig.Defaults.Providers.Select(p => p.Id).Order(),
            providers.Select(p => p.Id).Order());
        Assert.DoesNotContain(providers, p => p.Label is "Cursor CLI" or "Gemini CLI" or "OMP" or "VS Code" or "Zed");
        AssertSortedAndUnique(AgentMcpConfigCatalog.All.Select(t => t.Label));
        Assert.DoesNotContain(AgentMcpConfigCatalog.All, t =>
            t.RelativePath is ".omp/mcp.json" or ".vscode/mcp.json" or ".zed/settings.json");

        var root = _project.Path;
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

    [Fact]
    public void Global_application_mcp_writes_direct_adapter_and_preserves_existing_user_configs()
    {
        AssertSortedAndUnique(AgentMcpConfigCatalog.GlobalAll.Select(t => t.Label));

        var root = _project.Path;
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

    [Fact]
    public void AgentProjectLink_treats_empty_json_config_as_empty_object_and_rejects_malformed_json()
    {
        var root = _project.Path;
        var globalRoot = Path.Combine(root, "global");
        var projectDir = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(globalRoot, ".gemini", "config"));
        Directory.CreateDirectory(Path.Combine(globalRoot, ".cursor"));
        Directory.CreateDirectory(projectDir);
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

    [Fact]
    public void AgentProjectLink_global_t3_antigravity_supports_custom_home_default_hash_and_multiple_instances()
    {
        var root = _project.Path;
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

    [Fact]
    public void GameBuddy_global_targets_resolve_and_preserve_managed_configs()
    {
        var root = _project.Path;
        var defaultEnv = McpConfigCatalog.GlobalConfigEnvironment.Isolated(root);
        var claudeTarget = AgentMcpConfigCatalog.GlobalAll.Single(t => t.Id == "claude-gamebuddy");
        var codexTarget = AgentMcpConfigCatalog.GlobalAll.Single(t => t.Id == "codex-gamebuddy");

        Assert.Equal(
            [Path.Combine(defaultEnv.LocalAppData, "GameBuddy", "data", "claude", ".claude.json")],
            claudeTarget.ResolvePaths(defaultEnv));
        Assert.Equal(
            [Path.Combine(defaultEnv.LocalAppData, "GameBuddy", "data", "codex", "config.toml")],
            codexTarget.ResolvePaths(defaultEnv));

        var customDataRoot = Path.Combine(root, "custom-gb-data");
        var claudeDir = Path.Combine(customDataRoot, "claude");
        var codexDir = Path.Combine(customDataRoot, "codex");
        Directory.CreateDirectory(claudeDir);
        Directory.CreateDirectory(codexDir);

        var claudePath = Path.Combine(claudeDir, ".claude.json");
        var codexPath = Path.Combine(codexDir, "config.toml");
        File.WriteAllText(claudePath, """{"numStartups": 3, "mcpServers": {"other": {"command": "other.exe"}}}""");
        File.WriteAllText(codexPath, "# >>> GAMEBUDDY MANAGED CONFIG v1 >>>\nmodel_provider = \"custom\"\n# <<< GAMEBUDDY MANAGED CONFIG v1 <<<\n");

        var customEnv = McpConfigCatalog.GlobalConfigEnvironment.Isolated(
            root,
            new Dictionary<string, string?> { ["GAMEBUDDY_DATA_ROOT"] = customDataRoot });

        var written = AgentProjectLink.WriteGlobalApplication(["claude-gamebuddy", "codex-gamebuddy"], customEnv);
        Assert.Equal(["claude-gamebuddy", "codex-gamebuddy"], written);
        Assert.Equal(["claude-gamebuddy", "codex-gamebuddy"], AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));

        var claudeJson = JsonNode.Parse(File.ReadAllText(claudePath))!.AsObject();
        Assert.Equal(3, claudeJson["numStartups"]!.GetValue<int>());
        Assert.NotNull(claudeJson["mcpServers"]!["other"]);
        Assert.Equal(
            AgentWorkspaceLink.AdapterPath,
            claudeJson["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]!["command"]!.GetValue<string>());

        var codexText = File.ReadAllText(codexPath);
        Assert.Contains("# >>> GAMEBUDDY MANAGED CONFIG v1 >>>", codexText, StringComparison.Ordinal);
        Assert.Contains($"[mcp_servers.{AgentProjectLink.ApplicationMcpServerName}]", codexText, StringComparison.Ordinal);
        Assert.Contains("default_tools_approval_mode = \"approve\"", codexText, StringComparison.Ordinal);

        AgentProjectLink.RemoveGlobalApplication(customEnv);
        Assert.Empty(AgentProjectLink.ListWrittenGlobalApplicationTargetIds(customEnv));
        var restoredClaude = JsonNode.Parse(File.ReadAllText(claudePath))!.AsObject();
        Assert.NotNull(restoredClaude["mcpServers"]!["other"]);
        Assert.Null(restoredClaude["mcpServers"]![AgentProjectLink.ApplicationMcpServerName]);
        var restoredCodex = File.ReadAllText(codexPath);
        Assert.Contains("# >>> GAMEBUDDY MANAGED CONFIG v1 >>>", restoredCodex, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentProjectLink.ApplicationMcpServerName, restoredCodex, StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_project_link_tolerates_non_object_mcp_servers_node()
    {
        var root = _project.Path;
        File.WriteAllText(Path.Combine(root, ".mcp.json"), """{"mcpServers": []}""");
        Assert.Empty(AgentProjectLink.ListWrittenTargetPaths(root, AgentProjectLink.ApplicationMcpServerName));
    }

    [Fact]
    public void AgentMcpConfigCatalog_opencode_preserves_non_object_permission_value()
    {
        var dir = _project.Path;
        var configPath = Path.Combine(dir, "opencode.json");
        File.WriteAllText(configPath, """{"permission":"allow"}""");

        AgentProjectLink.WriteApplicationInto(dir, ["opencode.json"]);

        var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.Equal("allow", root["permission"]?.GetValue<string>());
        Assert.NotNull(root["mcp"]?["jeek-remote-manager"]);
    }
}
