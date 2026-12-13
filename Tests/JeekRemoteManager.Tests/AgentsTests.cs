using System.Text.Json.Nodes;
using JeekTools.Agents;
using static JeekTools.Agents.McpConfigCatalog;

namespace JeekRemoteManager.Tests;

public sealed class AgentsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("agents-").FullName;
    private readonly McpConfigManager manager = new("Example");
    private static readonly McpServerDefinition Server = new("sample-server", new("example.exe", ["--stdio"], "."));

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void CordisRoundTripKeepsScriptsCommentsBomAndMissingFinalNewline()
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = "# mine\r\n- insert:\r\n    - id: existing\n      config: !!js |\r\n        return { id: 2 }";
        File.WriteAllText(path, original, System.Text.Encoding.UTF8);
        var bytes = File.ReadAllBytes(path);
        var name = new string('a', 45);
        var server = new McpServerDefinition(name, new("O'Brien", ["--one", "!!js"], ".",
            new Dictionary<string, string> { ["KEY"] = "a'b" }), new(McpApprovalMode.AllowServer));
        manager.WriteProject(root, server, "test", [relative]);
        var text = File.ReadAllText(path);
        Assert.EndsWith(original, text);
        Assert.Contains("name: '@deepseek-ai/dsh-mcp-client'", text);
        Assert.Contains("transport: stdio", text);
        Assert.Contains($"serverName: '{CordisPatch.ServerName(name)}'", text);
        Assert.Contains("command: 'O''Brien'", text);
        Assert.Contains("cwd: '.'", text);
        Assert.Contains("'KEY': 'a''b'", text);
        Assert.DoesNotContain("approval", text);
        Assert.Matches("^[A-Za-z0-9_-]{32}$", CordisPatch.ServerName(name));
        Assert.NotEqual(CordisPatch.ServerName(name), CordisPatch.ServerName(name + "b"));
        Assert.NotEqual(CordisPatch.ServerName("a.b"), CordisPatch.ServerName("a-b"));
        Assert.Contains(relative, McpConfigManager.ListWrittenTargetPaths(root, name));
        manager.WriteProject(root, Server, "other", [relative]);
        manager.WriteProject(root, new(name, new("updated", [])), "update", [relative]);
        Assert.DoesNotContain("O''Brien", File.ReadAllText(path));
        Assert.Contains("command: 'updated'", File.ReadAllText(path));
        manager.RemoveProject(root, server);
        Assert.False(CordisPatch.ContainsManagedServer(path, Server.Name));
        Assert.Contains(relative, McpConfigManager.ListWrittenTargetPaths(root, Server.Name));
        manager.RemoveProject(root, Server);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("!!js |\n    process.env.MODE\n      ? 1\n      : 2")]
    [InlineData("!!js |-\n    process.env.MODE\n      ? { value: a & b }\n      : a * b - 1")]
    [InlineData("!!js >+\n    enabled\n      ? a\n      : b\n\n")]
    [InlineData(">\n    ? serverName\n    # JeekTools.Agents Cordis BEGIN literal")]
    [InlineData("'text\n    ? serverName\n    # JeekTools.Agents Cordis END literal'")]
    [InlineData("\"text\n    ? &anchor *alias {}\"")]
    public void CordisPreservesYamlIndicatorsInsideScalars(string value)
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = "- config: " + value;
        File.WriteAllText(path, original);
        manager.WriteProject(root, Server, "rules", [relative]);
        Assert.EndsWith(original, File.ReadAllText(path));
        Assert.Contains(relative, McpConfigManager.ListWrittenTargetPaths(root, Server.Name));
        Assert.Equal(!value.StartsWith("!!js", StringComparison.Ordinal), CordisPatch.ContainsManagedServer(path));
        manager.RemoveProject(root, Server);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("- ? serverName\n  : other")]
    [InlineData("- config:\n    ? [a, b]\n    : other")]
    public void CordisRejectsExplicitKeysWithoutNameConflict(string original)
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, original);
        var error = Assert.Throws<InvalidOperationException>(() => manager.WriteProject(root, Server, "rules", [relative]));
        Assert.Contains("explicit YAML key", error.Message);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("GITHUB_TOKEN: !!js process.env.GITHUB_TOKEN", false)]
    [InlineData("GITHUB_TOKEN: '!!js literal' # !!js comment", true)]
    public void CordisPreservesForeignEnvironmentButNeverAutoLoadsScripts(string variable, bool load)
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = "# existing\n- insert:\n    - id: existing\n      config:\n        serverName: other\n        env:\n          " + variable;
        File.WriteAllText(path, original);
        manager.WriteProject(root, Server, "rules", [relative]);
        Assert.EndsWith(original, File.ReadAllText(path));
        Assert.Equal(load, CordisPatch.ContainsManagedServer(path));
        Assert.Contains(relative, McpConfigManager.ListWrittenTargetPaths(root, Server.Name));
        manager.RemoveProject(root, Server);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("- insert:\n    - id: existing\n      name: '@deepseek-ai/dsh-mcp-client'\n      config:\n        !!str serverName: sample-server\n        transport: stdio\n        command: 'existing.exe'")]
    [InlineData("- insert:\n    - !!str id: jeek-sample-server")]
    [InlineData("- !<tag:yaml.org,2002:str> serverName: other")]
    [InlineData("- !custom key: other")]
    [InlineData("- insert:\n    - config: { serverName: sample-server }")]
    [InlineData("- insert: [ { id: other } ]")]
    [InlineData("- ? serverName\n  : sample-server")]
    [InlineData("- insert: &other\n    - id: existing\n- insert: *other")]
    [InlineData("- id: *missing")]
    [InlineData("- id: |-\n    jeek-sample-server")]
    [InlineData("- serverName: >-\n    sample-server")]
    [InlineData("- id: !!js process.env.ID")]
    [InlineData("- id: !!str other")]
    [InlineData("- id: one\n  id: two")]
    [InlineData("- insert:\n    - id: one\n      config:\n        serverName: sample-server\n       bad: indent")]
    [InlineData("- insert: !!js 'unsafe'")]
    [InlineData("- insert:\n    - id: other\n      config:\n        \"server\\u004eame\": sample-server")]
    [InlineData("- insert: broken")]
    [InlineData("- insert:\n    - broken")]
    [InlineData("- insert:\n    - id: other\n    - id: other")]
    [InlineData("- insert:\n    - id: other\n      config:\n        command: good\n          broken")]
    [InlineData("root: {}")]
    [InlineData("- insert:\nother: invalid")]
    [InlineData("- insert: [")]
    [InlineData("- insert: 'unfinished")]
    [InlineData("- insert: { id: jeek-sample-server }")]
    [InlineData("- insert:\n    - id: 'jeek-sample-server'")]
    [InlineData("- insert:\n    - config:\n        \"serverName\": \"sample-server\" # mine")]
    public void CordisRejectsAmbiguousOrConflictingYaml(string original)
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, original);
        Assert.Throws<InvalidOperationException>(() => manager.WriteProject(root, Server, "rules", [relative]));
        Assert.Equal(original, File.ReadAllText(path));
        File.Delete(path);
        manager.WriteProject(root, Server, "rules", [relative]);
        File.AppendAllText(path, original);
        Assert.False(CordisPatch.ContainsManagedServer(path));
        Assert.False(CordisPatch.ContainsManagedServer(path, Server.Name));
    }

    [Fact]
    public void CordisRejectsBrokenMarkersAndCleansOnlyProjectFolder()
    {
        const string relative = ".dsh/mcp.patch.yml";
        var path = Path.Combine(root, relative);
        manager.WriteProject(root, Server, "rules", [relative]);
        var text = File.ReadAllText(path);
        var body = text[(text.IndexOf('\n') + 1)..text.LastIndexOf('#')].Replace("\r\n", "\n");
        static string Digest(string value) => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
        var forged = text.Replace("'example.exe'", "!!js 'unsafe'").Replace(Digest(body),
            Digest(body.Replace("'example.exe'", "!!js 'unsafe'")));
        foreach (var broken in new[] { text[(text.IndexOf('\n') + 1)..], text[..text.LastIndexOf('#')],
                     text.Replace("example.exe", "other"), text + text, forged })
        {
            File.WriteAllText(path, broken);
            Assert.False(CordisPatch.ContainsManagedServer(path));
            Assert.Throws<InvalidOperationException>(() => manager.RemoveProject(root, Server));
            Assert.Equal(broken, File.ReadAllText(path));
        }
        File.WriteAllText(path, text);
        manager.RemoveProject(root, Server);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        var home = Path.Combine(root, "isolated");
        var env = GlobalConfigEnvironment.Isolated(root, new Dictionary<string, string?> { ["DSH_HOME"] = home });
        manager.WriteGlobal(Server, ["deepseek-harness"], env);
        Assert.True(CordisPatch.ContainsManagedServer(Path.Combine(home, "cordis.patch.yml"), Server.Name));
        Assert.Equal(["deepseek-harness"], McpConfigManager.ListGlobalTargets(Server.Name, env));
        manager.RemoveGlobal(Server, env);
        Assert.Empty(Directory.GetFileSystemEntries(home));
    }

    [Fact]
    public void GeneratedWorkspaceUsesClientDefaultAndOnlyCleansOwnedSubtree()
    {
        var content = new AgentWorkspaceContent("team/task", "rules", Server, IncludeClaude: false);
        var dir = manager.EnsureWorkspace(root, content);
        Assert.Equal("rules", File.ReadAllText(Path.Combine(dir, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(dir, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(dir, ".claude/settings.local.json")));
        Assert.False(File.Exists(Path.Combine(dir, ".cursor/permissions.json")));
        Assert.DoesNotContain("approval", File.ReadAllText(Path.Combine(dir, ".codex/config.toml")));
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "opencode.json")))!;
        Assert.Null(json["permission"]);
        Assert.Equal("example.exe", json["mcp"]![Server.Name]!["command"]![0]!.GetValue<string>());
        Assert.Equal(All.Count, McpConfigManager.ListWrittenTargetPaths(dir, Server.Name).Count);
        Directory.CreateDirectory(Path.Combine(dir, ".zed"));
        Directory.CreateDirectory(Path.Combine(root, ".zed"));
        manager.EnsureWorkspace(root, content with { IncludeClaude = true, AgentsMarkdown = "new" });
        Assert.False(Directory.Exists(Path.Combine(dir, ".zed")));
        Assert.True(Directory.Exists(Path.Combine(root, ".zed")));
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Path.Combine(dir, "CLAUDE.md")));
        Assert.Throws<ArgumentException>(() => manager.EnsureWorkspace(root, content with { RelativePath = "../outside" }));
    }

    [Fact]
    public void NarrowingPermissionsRemovesStaleWorkspaceGrants()
    {
        void Refresh(McpApprovalMode mode) => McpConfigManager.WriteGeneratedConfigs(root,
            new(Server.Name, Server.Command, new(mode, ["read"])));
        Refresh(McpApprovalMode.AllowServer);
        Refresh(McpApprovalMode.AllowSelectedTools);
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        Assert.Contains("mcp__sample-server__read", Read(".claude/settings.local.json"));
        Assert.DoesNotContain("\"mcp__sample-server\"", Read(".claude/settings.local.json"));
        Assert.Contains("sample-server:read", Read(".cursor/permissions.json"));
        Assert.DoesNotContain("sample-server:*", Read(".cursor/permissions.json"));
        Assert.Contains("sample-server_read", Read("opencode.json"));
        Assert.DoesNotContain("allow", Read(".agents/mcp_config.json"));
        Assert.DoesNotContain("approve", Read(".codex/config.toml"));
        Refresh(McpApprovalMode.Ask);
        Assert.DoesNotContain("sample-server", Read(".cursor/permissions.json"));
        Assert.Contains("\"ask\"", Read("opencode.json"));
        Assert.Throws<ArgumentException>(() => new McpServerDefinition("sample", Server.Command,
            new(McpApprovalMode.AllowSelectedTools, ["*"])));
    }

    [Fact]
    public void OpenCodeSelectionDoesNotRetainWholeServerGrant()
    {
        var path = Path.Combine(root, "opencode.json");
        File.WriteAllText(path, """{"permission":{"bash":"ask"}}""");
        var all = new McpServerDefinition(Server.Name, Server.Command, new(McpApprovalMode.AllowServer));
        var few = new McpServerDefinition(Server.Name, Server.Command, new(McpApprovalMode.AllowSelectedTools, ["read"]));
        manager.WriteProject(root, all, "rules", ["opencode.json"]);
        manager.WriteProject(root, few, "rules", ["opencode.json"]);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("sample-server_*", text);
        Assert.Contains("sample-server_read", text);
        manager.RemoveProject(root, few);
        Assert.Equal("ask", JsonNode.Parse(File.ReadAllText(path))!["permission"]!["bash"]!.GetValue<string>());
    }

    [Fact]
    public void ProjectLinksPreserveUserFilesAndKeepTomlLast()
    {
        var toml = Path.Combine(root, ".codex/config.toml");
        var json = Path.Combine(root, ".mcp.json");
        var claude = Path.Combine(root, "CLAUDE.md");
        Directory.CreateDirectory(Path.GetDirectoryName(toml)!);
        Directory.CreateDirectory(Path.Combine(root, ".zed"));
        Directory.CreateDirectory(Path.Combine(root, ".cursor"));
        File.WriteAllText(claude, "# user\n");
        File.WriteAllText(json, """{"mcpServers":{"other":{}}}""");
        File.WriteAllText(toml, "model = \"a\"\n");
        string[] targets = [".mcp.json", ".codex/config.toml", ".grok/config.toml"];
        manager.WriteProject(root, Server, "first", targets);
        File.AppendAllText(toml, "user = true\n");
        manager.WriteProject(root, Server, "second", targets);
        var text = File.ReadAllText(toml);
        Assert.True(text.IndexOf("user = true", StringComparison.Ordinal) <
            text.IndexOf("[mcp_servers.sample-server]", StringComparison.Ordinal));
        Assert.DoesNotContain("first", File.ReadAllText(claude));
        manager.RemoveProject(root, Server);
        Assert.Equal("# user\n", File.ReadAllText(claude));
        Assert.Contains("other", File.ReadAllText(json));
        Assert.DoesNotContain(Server.Name, File.ReadAllText(json));
        Assert.DoesNotContain(Server.Name, File.ReadAllText(toml));
        Assert.False(File.Exists(Path.Combine(root, "AGENTS.md")));
        Assert.False(Directory.Exists(Path.Combine(root, ".grok")));
        Assert.True(Directory.Exists(Path.Combine(root, ".zed")));
        Assert.True(Directory.Exists(Path.Combine(root, ".cursor")));
    }

    [Fact]
    public void UnlinkAfterRestartKeepsUserPlaceholders()
    {
        var claude = Path.Combine(root, "CLAUDE.md");
        File.WriteAllText(claude, "@AGENTS.md\n");
        Directory.CreateDirectory(Path.Combine(root, ".cursor"));
        Directory.CreateDirectory(Path.Combine(root, ".codex"));
        File.WriteAllText(Path.Combine(root, ".codex/config.toml"), "");
        File.WriteAllText(Path.Combine(root, ".mcp.json"), "{}");
        manager.WriteProject(root, Server, "rules");
        manager.WriteProject(root, Server, "updated");
        new McpConfigManager("Example").RemoveProject(root, Server);
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(claude));
        Assert.True(Directory.Exists(Path.Combine(root, ".cursor")));
        Assert.Empty(File.ReadAllText(Path.Combine(root, ".codex/config.toml")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(root, ".mcp.json")).Trim());
        Assert.False(File.Exists(Path.Combine(root, "AGENTS.md")));
    }

    [Fact]
    public void PortableLauncherIsSharedAndConflictsFailBeforeWriting()
    {
        var links = new McpConfigManager("Example", new("start.cmd", "rem owned\n%LocalAppData%\\sample.exe", "owned"));
        var path = Path.Combine(root, "start.cmd");
        File.WriteAllText(path, "user script");
        Assert.Throws<InvalidOperationException>(() => links.WriteProject(root, Server, "rules"));
        Assert.Single(Directory.GetFiles(root));
        File.Delete(path);
        var first = new McpServerDefinition("one", new("cmd", ["/c", "start.cmd"]));
        var second = new McpServerDefinition("two", first.Command);
        links.WriteProject(root, first, "one");
        links.WriteProject(root, second, "two");
        links.RemoveProject(root, first);
        Assert.True(File.Exists(path));
        links.RemoveProject(root, second);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void GlobalTargetsRespectIsolatedHomesAndEveryT3Instance()
    {
        var homes = new[] { "T3CODE_HOME", "CODEX_HOME", "COPILOT_HOME", "GROK_HOME", "PI_CODING_AGENT_DIR" }
            .ToDictionary(k => k, k => (string?)Path.Combine(root, k));
        var env = GlobalConfigEnvironment.Isolated(root, homes);
        var user = Directory.CreateDirectory(Path.Combine(root, "T3CODE_HOME/userdata"));
        File.WriteAllText(Path.Combine(user.FullName, "settings.json"),
            """{"providerInstances":{"one":{"driver":"antigravity"},"two":{"driver":"antigravity"}}}""");
        var t3 = GlobalAll.Single(t => t.Id == "antigravity-t3").ResolvePaths(env);
        Assert.Equal(2, t3.Count);
        Assert.Contains(t3, p => p.Contains(ComputeT3ProviderInstanceHash("two"), StringComparison.Ordinal));
        manager.WriteGlobal(Server, environment: env);
        Assert.Equal(GlobalAll.Count, McpConfigManager.ListGlobalTargets(Server.Name, env).Count);
        foreach (var folder in homes.Values)
            Assert.True(Directory.Exists(folder));
        foreach (var path in GlobalAll.SelectMany(t => t.ResolvePaths(env)))
        {
            Assert.StartsWith(root, path);
            Assert.DoesNotContain("cwd", File.ReadAllText(path));
        }
        Assert.False(File.Exists(Path.Combine(root, "AGENTS.md")));
        manager.RemoveGlobal(Server, env);
        foreach (var path in GlobalAll.SelectMany(t => t.ResolvePaths(env)))
        {
            Assert.False(File.Exists(path));
            Assert.True(Directory.Exists(Path.GetDirectoryName(path)));
        }
    }
}
