using System.Text.Json;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;
using JeekTools.Agents;
using JeekTools.Agents.Windows;

namespace JeekRemoteManager.Tests;

public class AgentConfigTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void NullCollectionsPreserveDefaultsAndSiblingOverrides()
    {
        var defaults = AgentRegistryConfig.Defaults;
        var original = defaults.ToJson();
        var overlay = AgentRegistryConfig.Parse("""
            {"Providers":null,"GlobalTargets":null,
             "ProjectTargets":[{"Id":"codex","Path":"custom/config.toml","Format":null}]}
            """);
        var merged = AgentRegistryConfig.Merge(defaults, overlay);
        Assert.Equal(defaults.Providers.Select(p => p.Id), merged.Providers.Select(p => p.Id));
        Assert.Equal(defaults.GlobalTargets, merged.GlobalTargets);
        var codex = defaults.ProjectTargets.Single(t => t.Id == "codex");
        Assert.Equal(codex with { Path = "custom/config.toml" }, merged.ProjectTargets.Single(t => t.Id == "codex"));

        var nested = AgentRegistryConfig.Parse("""
            {"ProjectTargets":null,"Providers":[{"Id":"pi","Surfaces":null},
             {"Id":"codex","DisplayName":null,"Surfaces":[{"Id":"terminal","Install":null,
              "LaunchModes":null,"Probe":{"Executables":null},"Launch":{"Arguments":null},"Enabled":false}]}]}
            """);
        var omitted = AgentRegistryConfig.Parse("""
            {"Providers":[{"Id":"codex","Surfaces":[{"Id":"terminal","Enabled":false}]}]}
            """);
        Assert.Equal(AgentRegistryConfig.Merge(defaults, omitted).ToJson(),
            AgentRegistryConfig.Merge(defaults, nested).ToJson());
        Assert.Equal(original, defaults.ToJson());
    }

    [Fact]
    public void TemplateRoundTripsAndOverlayPreservesUnspecifiedFields()
    {
        var json = AgentRegistryConfig.Defaults.ToJson();
        var defaults = AgentRegistryConfig.Parse(json);
        Assert.Equal(json, defaults.ToJson());
        string[] required = [
            "antigravity/terminal", "antigravity/desktop", "antigravity/ide",
            "claude/terminal", "claude/desktop", "codex/terminal", "codex/desktop",
            "deepseek-harness/terminal", "deepseek-harness/desktop", "copilot/terminal", "copilot/desktop",
            "grok/terminal", "grok/desktop", "opencode/terminal", "pi/terminal", "t3-code/desktop"
        ];
        var surfaces = defaults.Providers.SelectMany(p => p.Surfaces!.Select(s => $"{p.Id}/{s.Id}")).ToArray();
        Assert.Distinct(surfaces, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(required.Except(surfaces));
        var config = AgentRegistryConfig.Parse("""
            { // partial, case-insensitive override
              "providers":[{"id":"CODEX","surfaces":[
                {"id":"terminal","probe":{"paths":["C:/custom.exe"]}},
                {"id":"desktop","enabled":false}]},{"id":"pi","enabled":false}],
              "projectTargets":[{"id":"codex","path":"new/config.toml"},{"id":"shared","enabled":false}],
              "globalTargets":[{"id":"claude-code","enabled":false}], }
            """);
        var merged = AgentRegistryConfig.Merge(defaults, config);
        var cli = merged.Providers.Single(p => p.Id == "codex").Surfaces![0];
        Assert.Equal(["C:/custom.exe"], cli.Probe!.Paths!);
        Assert.Contains("codex.exe", cli.Probe.Executables!);
        Assert.Equal(["--no-alt-screen"], cli.Launch!.Arguments!);
        var runtime = WindowsAgents.Create(config: merged);
        Assert.Equal(defaults.Providers.Select(p => p.Id).Except(["pi"]).Order(),
            runtime.Catalog.Providers.Select(p => p.Descriptor.Id).Order());
        Assert.Single(runtime.Catalog["codex"].Descriptor.Surfaces);
        Assert.Equal(defaults.ProjectTargets.Length - 1, runtime.Targets.Projects.Count);
        Assert.Contains(runtime.Targets.Projects, t => t.RelativePath == "new/config.toml" && t.SupportsApprovalMode);
        Assert.Equal(defaults.GlobalTargets.Length - 1, runtime.Targets.Globals.Count);
        Assert.Equal(json, defaults.ToJson());
    }

    [Fact]
    public void StoreWritesOnlyOverridesAndRecoversOnInvalidInput()
    {
        var store = new JsonFileAgentConfigStore(Path.Combine(_root.FullName, "Agents.json"));
        Assert.Empty(store.Load().Providers);
        Assert.False(File.Exists(store.FilePath));
        store.Save(new() { Providers = [new("pi", Enabled: false)] });
        store.Save(new() { Providers = [new("claude", "Renamed")] });
        Assert.Equal("claude", Assert.Single(store.Load().Providers).Id);
        Assert.DoesNotContain("codex", File.ReadAllText(store.FilePath));
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(Record.Exception(() => store.Save(new())) is IOException or UnauthorizedAccessException);
        Assert.Equal("claude", Assert.Single(store.Load().Providers).Id);
        Assert.Single(_root.GetFiles());
        File.WriteAllText(store.FilePath, "{");
        Exception? error = null;
        var runtime = AgentCliCatalog.LoadRuntime(store.FilePath, ex => error = ex);
        Assert.IsType<JsonException>(error);
        Assert.Equal(AgentRegistryConfig.Defaults.Providers.Select(p => p.Id).Order(),
            runtime.Catalog.Providers.Select(p => p.Descriptor.Id).Order());
        Assert.Equal("{", File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void PanelResolvesRenamedProvidersAndPrefersIdsOverLabels()
    {
        var runtime = WindowsAgents.Create(new Probe(false), config: new()
        {
            Providers = [
                new("copilot", "Renamed"),
                new("demo", "copilot", [new("terminal", Probe: new(EnvironmentVariables: ["DEMO"]))])
            ]
        });
        var providers = AgentCliCatalog.Discover(runtime: runtime);
        Assert.Equal("copilot", AgentCliDescriptor.Preferred(providers, "GitHub Copilot")?.Id);
        Assert.Equal("copilot", AgentCliDescriptor.Preferred(providers, "copilot")?.Id);
        Assert.Equal("demo", AgentCliDescriptor.Preferred(providers, "demo")?.Id);
    }

    private sealed class Probe(bool protocol) : AgentProbeEnvironment
    {
        public override bool Exists(string path) => path == @"C:\Custom\demo.exe";
        public override string Folder(Environment.SpecialFolder folder) => @"C:\Custom";
        public override string? Variable(string name) => name == "DEMO" ? @"C:\Custom\demo.exe" : null;
        public override string? LinkTarget(string path, bool directory) => null;
        public override bool IsUriSchemeRegistered(string scheme) => protocol && scheme == "demo";
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JsonOnlyAgentPlansAllModes(bool protocol)
    {
        var config = AgentRegistryConfig.Parse("""
            {"Providers":[{"Id":"demo","Surfaces":[
              {"Id":"terminal","Probe":{"EnvironmentVariables":["DEMO"]},
               "Launch":{"Arguments":["--cwd","{workspace}"],"AllowSelectedTools":["{server}:{tool}"]}},
              {"Id":"desktop","Probe":{"Paths":["%LOCALAPPDATA%/demo.exe"],"Schemes":["demo"]},
               "Launch":{"DeepLink":"{scheme}://open?path={workspace_uri}","Arguments":["{workspace}"]}}
            ]}]}
            """);
        var runtime = WindowsAgents.Create(new Probe(protocol), config: config);
        var request = new AgentLaunchRequest("demo", AgentLaunchMode.EmbeddedTerminal, @"C:\A & B",
            new("test", new("adapter", []), new(McpApprovalMode.AllowSelectedTools, ["a", "b"])));
        foreach (var mode in new[] { AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal })
        {
            var cli = await runtime.PlanAsync(request with { LaunchMode = mode });
            Assert.Equal(["--cwd", @"C:\A & B", "test:a", "test:b"], cli?.Command?.Arguments);
        }
        var desktop = await runtime.PlanAsync(request with { LaunchMode = AgentLaunchMode.Desktop });
        if (protocol) Assert.Equal("demo://open/?path=C%3A%5CA%20%26%20B", desktop?.LauncherUri?.AbsoluteUri);
        else Assert.Equal([@"C:\A & B"], desktop?.Command?.Arguments);
    }

    [Fact]
    public void CustomTargetsRespectWorkspaceProjectAndGlobalScope()
    {
        var runtime = WindowsAgents.Create(config: new()
        {
            ProjectTargets = [new("demo", Path: ".demo/mcp.json", JsonRootKey: "servers")],
            GlobalTargets = [new("demo", Path: "%APPDATA%/demo.toml", Format: McpConfigCatalog.ConfigFormat.Toml)]
        });
        var manager = new McpConfigManager("demo", targets: runtime.Targets);
        var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(_root.FullName);
        var server = new McpServerDefinition("demo", new("adapter", []));
        var ws = manager.EnsureWorkspace(_root.FullName, new AgentWorkspaceContent("generated", "hello", server));
        Assert.Contains("servers", File.ReadAllText(Path.Combine(ws, ".demo/mcp.json")));
        manager.WriteProject(_root.FullName, server, "hello", [".demo/mcp.json"]);
        Assert.False(File.Exists(Path.Combine(_root.FullName, ".mcp.json")));
        manager.WriteGlobal(server, ["demo"], env);
        Assert.Contains("[mcp_servers.demo]", File.ReadAllText(Path.Combine(env.AppData, "demo.toml")));
        manager.RemoveProject(_root.FullName, server);
        manager.RemoveGlobal(server, env);
        Assert.False(File.Exists(Path.Combine(_root.FullName, ".demo/mcp.json")));
        Assert.False(File.Exists(Path.Combine(env.AppData, "demo.toml")));
        Assert.Throws<ArgumentException>(() => WindowsAgents.Create(config: new()
            { ProjectTargets = [new("escape", Path: "../escape.json")] }));
    }

    [Fact]
    public void SettingsService_normalizes_ide_run_mode_to_cli()
    {
        var root = _root.FullName;
        var machinePath = Path.Combine(root, "machine.json");
        var roamingPath = Path.Combine(root, "roaming.json");
        File.WriteAllText(machinePath, """{"AiRunMode":3,"AiGrokRunMode":3}""");
        File.WriteAllText(roamingPath, "{}");

        var service = new SettingsService(machinePath, roamingPath);
        Assert.Equal(AgentCliRunMode.Cli, service.Settings.AiRunMode);
        Assert.Equal(AgentCliRunMode.Cli, service.Settings.AiGrokRunMode);
    }

    private sealed class OptionalProviderProbe(bool installed) : AgentProbeEnvironment
    {
        public override string Folder(Environment.SpecialFolder folder) => @"C:\Demo";
        public override string? Variable(string name) => null;
        public override bool Exists(string path) => installed && path == @"C:\Demo\Programs\PrivateHost\PrivateHost.exe";
        public override IEnumerable<string> Files(string directory, string pattern) => [];
        public override string? LinkTarget(string path, bool directory) => null;
        public override string? FindProtocolHandler(string scheme) => null;
        public override bool IsUriSchemeRegistered(string scheme) => false;
    }

    [Fact]
    public void Optional_provider_and_global_targets_hide_when_unavailable()
    {
        var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(_root.FullName);
        var overlay = AgentRegistryConfig.Parse("""
            {
              "Providers": [{
                "Id": "private-host",
                "DisplayName": "Private Host",
                "HideWhenUnavailable": true,
                "Surfaces": [{
                  "Id": "desktop",
                  "Probe": { "Paths": ["%LOCALAPPDATA%/Programs/PrivateHost/PrivateHost.exe"] },
                  "Launch": { "Strategy": "t3-code-app" }
                }]
              }],
              "GlobalTargets": [
                { "Id": "claude-private", "Label": "Claude Code (Private)", "Path": "%LOCALAPPDATA%/PrivateHost/claude.json", "RequiresProvider": "private-host" },
                { "Id": "codex-private", "Label": "Codex (Private)", "Format": "Toml", "Path": "%LOCALAPPDATA%/PrivateHost/config.toml", "SupportsApprovalMode": true, "RequiresProvider": "private-host" }
              ]
            }
            """);

        var missingRuntime = WindowsAgents.Create(new OptionalProviderProbe(false), config: overlay);
        var missingProviders = AgentCliCatalog.Discover(runtime: missingRuntime);
        Assert.DoesNotContain(missingProviders, p => p.Id == "private-host");
        var missingGlobals = AgentMcpConfigCatalog.VisibleGlobalTargets(env, missingRuntime);
        Assert.DoesNotContain(missingGlobals, t => t.Id is "claude-private" or "codex-private");

        // An already-written global target stays visible so the user can still remove it.
        var manager = new McpConfigManager("JeekRemoteManager", targets: missingRuntime.Targets);
        manager.WriteGlobal(
            new McpServerDefinition(AgentProjectLink.ApplicationMcpServerName, new("adapter", [])),
            ["codex-private"],
            env);
        var withWrittenGlobals = AgentMcpConfigCatalog.VisibleGlobalTargets(env, missingRuntime);
        Assert.Contains(withWrittenGlobals, t => t.Id == "codex-private");
        Assert.DoesNotContain(withWrittenGlobals, t => t.Id == "claude-private");

        var installedRuntime = WindowsAgents.Create(new OptionalProviderProbe(true), config: overlay);
        var installedProviders = AgentCliCatalog.Discover(runtime: installedRuntime);
        Assert.Contains(installedProviders, p => p.Id == "private-host" && p.IsAvailable);
        Assert.True(AgentCliCatalog.UsesAsyncDesktopLauncher(
            installedProviders.Single(p => p.Id == "private-host"), installedRuntime));
        var installedGlobals = AgentMcpConfigCatalog.VisibleGlobalTargets(env, installedRuntime);
        Assert.Contains(installedGlobals, t => t.Id == "claude-private");
        Assert.Contains(installedGlobals, t => t.Id == "codex-private");
    }

    private sealed class AcpFileProbe(bool scriptExists) : AgentProbeEnvironment
    {
        public override string Folder(Environment.SpecialFolder folder) => @"C:\Custom";
        public override string? Variable(string name) => null;
        public override bool Exists(string path) =>
            path == @"C:\Custom\node.exe"
            || (scriptExists && path == @"C:\Custom\bridge.mjs");
        public override IEnumerable<string> Files(string directory, string pattern) => [];
        public override string? LinkTarget(string path, bool directory) => null;
        public override string? FindProtocolHandler(string scheme) => null;
        public override bool IsUriSchemeRegistered(string scheme) => false;
    }

    [Fact]
    public async Task AcpSurfaceRespectsRequiredFilesAndMapsToAcpRunMode()
    {
        var overlay = AgentRegistryConfig.Parse("""
            {
              "Providers": [{
                "Id": "nexus-demo",
                "DisplayName": "Nexus Demo",
                "HideWhenUnavailable": true,
                "Surfaces": [{
                  "Id": "acp",
                  "Surface": "Acp",
                  "Probe": {
                    "Paths": ["%LOCALAPPDATA%/node.exe"],
                    "RequiredFiles": ["%LOCALAPPDATA%/bridge.mjs"]
                  },
                  "Launch": {
                    "Arguments": ["C:\\Custom\\bridge.mjs", "agy"]
                  }
                }]
              }]
            }
            """);

        var missing = AgentCliCatalog.Discover(runtime: WindowsAgents.Create(new AcpFileProbe(false), config: overlay));
        Assert.DoesNotContain(missing, p => p.Id == "nexus-demo");

        var runtime = WindowsAgents.Create(new AcpFileProbe(true), config: overlay);
        var available = AgentCliCatalog.Discover(runtime: runtime);
        var nexus = available.Single(p => p.Id == "nexus-demo");
        Assert.Equal([AgentCliRunMode.Acp], AgentCliCatalog.RunModesFor(nexus));
        Assert.Equal(AgentLaunchMode.Acp, AgentCliCatalog.Mode(AgentCliRunMode.Acp));
        Assert.Equal(AgentSurface.Acp, AgentCliCatalog.SurfaceKindFor(AgentCliRunMode.Acp));

        var plan = await runtime.PlanAsync(new AgentLaunchRequest("nexus-demo", AgentLaunchMode.Acp, _root.FullName));
        Assert.Equal(@"C:\Custom\node.exe", plan?.Command?.FileName);
        Assert.Equal([@"C:\Custom\bridge.mjs", "agy"], plan?.Command?.Arguments);
    }

    [Fact]
    public void SettingsService_preserves_acp_run_mode()
    {
        var root = _root.FullName;
        var machinePath = Path.Combine(root, "machine.json");
        var roamingPath = Path.Combine(root, "roaming.json");
        File.WriteAllText(machinePath, """{"AiRunMode":4,"AiGrokRunMode":4}""");
        File.WriteAllText(roamingPath, "{}");

        var service = new SettingsService(machinePath, roamingPath);
        Assert.Equal(AgentCliRunMode.Acp, service.Settings.AiRunMode);
        Assert.Equal(AgentCliRunMode.Acp, service.Settings.AiGrokRunMode);
    }

    [Fact]
    public void SharedAgentConfigEditorPreservesTargetsAndValidatesCustomEntries()
    {
        var existing = new AgentRegistryConfig
        {
            ProjectTargets = [new("custom-proj", Path: ".custom/mcp.json")],
            GlobalTargets = [new("custom-glob", Path: "%USERPROFILE%/custom.json")]
        };
        var state = AgentConfigEditorState.Load(AgentRegistryConfig.Defaults, existing);

        var badAcp = state.AddCustomAcp("Missing Command ACP");
        var errors = state.Validate();
        Assert.Contains(errors, e => e.Kind == AgentConfigValidationErrorKind.MissingCustomCommand && e.ProviderId == badAcp.Id);

        badAcp.Surfaces[0].Command = "node";
        badAcp.Surfaces[0].Arguments.Add("server.mjs");

        // Adding an ACP surface onto built-in Claude
        var claude = state.Providers.Single(p => p.Id == "claude");
        var claudeAcp = state.AddAcpSurface(claude);
        Assert.NotNull(claudeAcp);
        claudeAcp!.Command = "npx";
        claudeAcp.Arguments.AddRange(["-y", "@agentclientprotocol/claude-agent-acp"]);
        claude.Environment.Add(new EditableEnvironmentEntry { Key = "CLAUDE_CONFIG_DIR", Value = @"D:\ClaudeConfig" });

        Assert.Empty(state.Validate());
        var overlay = state.BuildOverlay();
        Assert.Single(overlay.ProjectTargets);
        Assert.Single(overlay.GlobalTargets);
        Assert.Equal(2, overlay.Providers.Length);
        Assert.Contains(overlay.Providers, p => p.Id == "claude" && p.Environment?["CLAUDE_CONFIG_DIR"] == @"D:\ClaudeConfig");
        Assert.Contains(overlay.Providers, p => p.Id == badAcp.Id);

        // Default shared directory lives under ApplicationData/JeekTools/Agents when env var is unset.
        Assert.EndsWith(Path.Combine("JeekTools", "Agents"), SharedAgentConfigStore.DefaultDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsService_preserves_api_run_mode()
    {
        var root = _root.FullName;
        var machinePath = Path.Combine(root, "machine.json");
        var roamingPath = Path.Combine(root, "roaming.json");
        File.WriteAllText(machinePath, """{"AiRunMode":5,"AiGrokRunMode":5}""");
        File.WriteAllText(roamingPath, "{}");

        var service = new SettingsService(machinePath, roamingPath);
        Assert.Equal(AgentCliRunMode.Api, service.Settings.AiRunMode);
        Assert.Equal(AgentCliRunMode.Api, service.Settings.AiGrokRunMode);
    }
}
