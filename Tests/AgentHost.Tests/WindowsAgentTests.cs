using JeekTools.Agents;
using JeekTools.Agents.Windows;
using JeekTools.Agents.Windows.Terminal;

namespace AgentHost.Tests;

internal sealed class IsolatedProbe : AgentProbeEnvironment
{
    public HashSet<string> Paths { get; init; } = [];
    public HashSet<string> Protocols { get; init; } = [];
    public bool All { get; init; }
    public override string Folder(Environment.SpecialFolder folder) => @"C:\Demo";
    public override string? Variable(string name) => name == "PATH" ? @"C:\Path" : null;
    public override bool Exists(string path) => All || Paths.Contains(path);
    public override IEnumerable<string> Files(string directory, string pattern) =>
        All ? [Path.Combine(directory, "T3 Code.exe")] : [];
    public override string? LinkTarget(string path, bool directory) =>
        path == @"C:\Path\codex.exe" ? @"C:\mise.exe" : null;
    public override string? FindProtocolHandler(string scheme) =>
        scheme == "cursor" ? @"""C:\Old\Cursor.exe"" ""%1""" : null;
    public override bool IsUriSchemeRegistered(string scheme) => Protocols.Contains(scheme);
}

public class WindowsAgentTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    [Fact]
    public async Task HarnessPlansUseOnlyValidatedConfiguredPatches()
    {
        const string id = "deepseek-harness";
        var probe = new IsolatedProbe { Paths = [@"C:\Demo\npm\dsh.cmd"], Protocols = ["dsh"] };
        var root = Directory.CreateTempSubdirectory("dsh test ");
        try
        {
            var config = AgentRegistryConfig.Parse("""
                {"ProjectTargets":[{"Id":"deepseek-harness","Path":".custom/local.yml"}],
                 "GlobalTargets":[{"Id":"custom","Format":"CordisPatch","Path":"%DSH_HOME%/custom.yml"}]}
                """);
            var runtime = WindowsAgents.Create(probe, config: config);
            var server = new McpServerDefinition("demo", new("adapter", []), new(McpApprovalMode.AllowServer));
            var request = new AgentLaunchRequest(id, AgentLaunchMode.EmbeddedTerminal, root.FullName, server);
            var desktop = request with { LaunchMode = AgentLaunchMode.Desktop };
            var plan = (await runtime.PlanAsync(desktop))!;
            Assert.Equal("dsh://open", plan.LauncherUri!.OriginalString);
            Assert.False(plan.Provider.Surface.Capabilities.SupportsWorkspace);
            Assert.False(plan.Provider.Surface.Capabilities.SupportsNewConversation);
            Assert.Equal("https://deepseek.com/download/", (await runtime.GetInstallPlanAsync(desktop))!.DownloadPage!.AbsoluteUri);
            Assert.Equal("npm install -g @deepseek-ai/dsh", (await runtime.GetInstallPlanAsync(request))!.Command!.Arguments.Last());
            var cli = (await runtime.PlanAsync(request))!.Command!;
            Assert.Equal(@"C:\Demo\npm\dsh.cmd", cli.FileName);
            Assert.Equal(["web", "--port", "0"], cli.Arguments);
            var file = Path.Combine(root.FullName, ".custom", "local.yml");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "- insert: !!js 'unsafe'");
            Assert.Equal(cli.Arguments, (await runtime.PlanAsync(request))!.Command!.Arguments);
            McpConfigManager.WriteGeneratedConfigs(root.FullName, server, targets: runtime.Targets.Projects);
            Assert.Equal(["web", "--port", "0", "--patch", file],
                (await runtime.PlanAsync(request with { LaunchMode = AgentLaunchMode.ExternalTerminal }))!.Command!.Arguments);
            var disabled = WindowsAgents.Create(probe, config: new() { ProjectTargets = [new(id, Enabled: false)] });
            Assert.Equal(cli.Arguments, (await disabled.PlanAsync(request))!.Command!.Arguments);
            var managed = File.ReadAllText(file);
            foreach (var foreign in new[] { "# JeekTools.Agents Cordis BEGIN broken",
                "- insert: !!js 'unsafe'", "- insert:\n    - !!str id: jeek-demo",
                "- insert:\n    - config:\n        !!str serverName: demo",
                "- insert:\n    - config:\n        env:\n          GITHUB_TOKEN: !!js process.env.GITHUB_TOKEN",
                "- insert: [", "      config: altered" })
            {
                File.WriteAllText(file, managed + foreign);
                Assert.Equal(cli.Arguments, (await runtime.PlanAsync(request))!.Command!.Arguments);
            }
            var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(root.FullName);
            new McpConfigManager("Demo", targets: runtime.Targets).WriteGlobal(server, ["custom"], env);
            Assert.True(CordisPatch.ContainsManagedServer(Path.Combine(root.FullName, ".dsh", "custom.yml")));
            probe.Paths.Add(@"C:\Path\dsh.exe");
            Assert.Contains(await runtime.DiscoverAsync(true), item => item.ExecutablePath == @"C:\Path\dsh.exe");
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CacheAndAvailabilityAreScopedToTheEnvironment()
    {
        var probe = new IsolatedProbe { Paths = [@"C:\Path\codex.exe", @"C:\Path\t3.cmd"], Protocols = ["claude"] };
        var clock = new Clock();
        var runtime = WindowsAgents.Create(probe, clock: clock);
        var first = await runtime.DiscoverAsync();
        Assert.Equal(10, runtime.Catalog.Providers.Count());
        Assert.Equal(19, first.Count);
        AgentProviderInfo Desktop(string id) => first.Single(i => i.Provider.Id == id && i.Surface.Surface == AgentSurface.Desktop);
        Assert.Equal(AgentAvailability.ProtocolRegistered, Desktop("claude").Availability);
        Assert.Null(Desktop("claude").ExecutablePath);
        Assert.Equal(AgentAvailability.WebLauncher, Desktop("copilot").Availability);
        Assert.False(Desktop("copilot").Surface.Capabilities.SupportsWorkspace);
        Assert.Equal(AgentAvailability.Missing, Desktop("grok").Availability);
        Assert.Equal(AgentAvailability.Missing, Desktop("t3-code").Availability);
        Assert.Equal(AgentAvailability.InstallerAvailable, Desktop("codex").Availability);
        Assert.Equal(@"C:\Path\codex.exe", Desktop("codex").ExecutablePath);
        var request = new AgentLaunchRequest("codex", AgentLaunchMode.Desktop, @"C:\Demo & 100%");
        Assert.Equal("app", (await runtime.PlanAsync(request))!.Command!.Arguments[0]);
        probe.Protocols.Add("codex");
        probe.Paths.Add(@"C:\Old\Cursor.exe");
        Assert.Same(first, await runtime.DiscoverAsync());
        var second = await runtime.DiscoverAsync(true);
        Assert.NotSame(first, second);
        Assert.Contains(second, i => i.ExecutablePath == @"C:\Old\Cursor.exe");
        Assert.Equal("codex://threads/new?path=C%3A%5CDemo%20%26%20100%25", (await runtime.PlanAsync(request))!.LauncherUri!.AbsoluteUri);
        clock.Seconds = 5;
        Assert.NotSame(second, await runtime.DiscoverAsync());
        Assert.Equal(AgentInstallKind.DownloadPage, (await runtime.GetInstallPlanAsync(request with { ProviderId = "grok" }))!.Kind);
    }

    [Fact]
    public async Task AllRegisteredModesHavePlansAndBoundedApprovals()
    {
        var runtime = WindowsAgents.Create(new IsolatedProbe { All = true, Protocols = ["codex", "claude", "dsh"] },
            "extension.ts", () => true);
        var server = new McpServerDefinition("demo", new("adapter", []), new(McpApprovalMode.AllowServer, ["hello"]));
        foreach (var info in await runtime.DiscoverAsync())
        foreach (var mode in info.Surface.LaunchModes)
        {
            var plan = await runtime.PlanAsync(new(info.Provider.Id, mode, @"C:\Demo", server));
            Assert.NotNull(plan);
            Assert.True(plan.Command != null || plan.LauncherUri != null || plan.Instructions == "t3 app");
            if (info.Surface.Surface != AgentSurface.Terminal) continue;
            var args = plan.Command!.Arguments;
            switch (info.Provider.Id)
            {
                case "claude": Assert.Contains("mcp__demo__hello", args); break;
                case "copilot": Assert.Contains("--allow-tool=demo", args); break;
                case "grok": Assert.Contains("MCPTool(demo__hello)", args); break;
                case "codex": Assert.Contains("features.daemon_auto_start=false", args); break;
                case "deepseek-harness": Assert.Equal(["web", "--port", "0"], args); break;
                case "pi": Assert.Contains("extension.ts", args); break;
                default: Assert.Empty(args); break;
            }
        }
        Assert.Equal(["--no-alt-screen"], WindowsAgents.BuildInteractiveArguments(AgentCliKind.Codex, null, null, () => false));
        Assert.Empty(WindowsAgents.BuildInteractiveArguments(AgentCliKind.Copilot,
            new("demo", new("adapter", []), new(McpApprovalMode.AllowSelectedTools, ["hello"])), null));
    }

    private sealed class T3(T3CodeDesktop.DesktopProfile? profile = null)
        : T3CodeDesktop(profile ?? T3CodeProfile)
    {
        public int Attempts, Starts;
        public string? LastCli, LastApp;
        protected override bool TryStartApp(string exePath, out string? error)
        {
            Starts++;
            LastApp = exePath;
            error = null;
            return true;
        }
        protected override Task<OpenResult> RunAppCommandAsync(string cliPath, string workspace, CancellationToken token)
        {
            LastCli = cliPath;
            return Task.FromResult(new OpenResult(++Attempts == 2, null));
        }
    }

    private sealed class T3DerivativeProbe : AgentProbeEnvironment
    {
        public string? DataRoot { get; init; }
        public HashSet<string> Paths { get; init; } = [];
        public string? Scheme { get; init; }
        public string? Handler { get; init; }
        public override string Folder(Environment.SpecialFolder folder) => @"C:\Demo";
        public override string? Variable(string name) => name == "CUSTOM_T3_ROOT" ? DataRoot : null;
        public override bool Exists(string path) => Paths.Contains(path);
        public override IEnumerable<string> Files(string directory, string pattern) => [];
        public override string? LinkTarget(string path, bool directory) => null;
        public override string? FindProtocolHandler(string scheme) => scheme == Scheme ? Handler : null;
        public override bool IsUriSchemeRegistered(string scheme) => scheme == Scheme && Handler != null;
    }

    [Fact]
    public async Task ColdStartRetriesAndHonorsCancellation()
    {
        var locator = new AgentCliLocator(new IsolatedProbe { All = true });
        var t3 = new T3();
        Assert.True((await t3.OpenAsync(".", locator, default)).Success);
        Assert.Equal((2, 1), (t3.Attempts, t3.Starts));
        using var cancel = new CancellationTokenSource();
        var pending = new T3().OpenAsync(".", locator, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task T3CodeCompatibleDesktopAppLocatesCliProtocolAndColdStarts()
    {
        var probeConfig = new AgentProbeConfig(
            Paths: ["%CUSTOM_T3_ROOT%/t3/bin/fork.cmd", "%LOCALAPPDATA%/Fork/data/t3/bin/fork.cmd", "%LOCALAPPDATA%/Programs/Fork/Fork.exe"],
            Schemes: ["fork"],
            Strategy: "t3-code-app");

        var defaultProbe = new T3DerivativeProbe
        {
            Paths = [@"C:\Demo\Fork\data\t3\bin\fork.cmd", @"C:\Demo\Programs\Fork\Fork.exe"],
        };
        var defaultLocator = new AgentCliLocator(defaultProbe);
        Assert.Equal(@"C:\Demo\Fork\data\t3\bin\fork.cmd", defaultLocator.FindT3AppCli(probeConfig));
        Assert.Equal(@"C:\Demo\Programs\Fork\Fork.exe", defaultLocator.FindT3AppDesktop(probeConfig));

        var customProbe = new T3DerivativeProbe
        {
            DataRoot = @"D:\CustomRoot",
            Paths = [@"D:\CustomRoot\t3\bin\fork.cmd", @"D:\Apps\Fork\Fork.exe"],
            Scheme = "fork",
            Handler = @"""D:\Apps\Fork\Fork.exe"" ""%1""",
        };
        var customLocator = new AgentCliLocator(customProbe);
        var profile = T3CodeDesktop.FromSurface("Fork", probeConfig);
        Assert.Equal("fork app", profile.CommandName);
        Assert.Equal(@"D:\CustomRoot\t3\bin\fork.cmd", profile.FindCli(customLocator));
        Assert.Equal(@"D:\Apps\Fork\Fork.exe", profile.FindDesktop(customLocator));

        var runner = new T3(profile);
        Assert.True((await runner.OpenAsync(".", customLocator, default)).Success);
        Assert.Equal((2, 1), (runner.Attempts, runner.Starts));
        Assert.Equal(@"D:\CustomRoot\t3\bin\fork.cmd", runner.LastCli);
        Assert.Equal(@"D:\Apps\Fork\Fork.exe", runner.LastApp);

        var config = new AgentRegistryConfig
        {
            Providers = [new("fork", "Fork", [new("desktop", AgentSurface.Desktop, "Desktop", [AgentLaunchMode.Desktop],
                probeConfig, new(Strategy: "t3-code-app"))], HideWhenUnavailable: true)]
        };
        var runtime = WindowsAgents.Create(customProbe, config: config);
        var plan = await runtime.PlanAsync(new("fork", AgentLaunchMode.Desktop, @"C:\Demo"));
        Assert.NotNull(plan);
        Assert.Equal("t3 app", plan.Instructions);
        Assert.Equal(@"D:\CustomRoot\t3\bin\fork.cmd", plan.Provider.ExecutablePath);
    }

    private sealed class Launcher : IAgentLauncher
    {
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AgentLaunchResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token;
        public Task<AgentLaunchResult> LaunchAsync(AgentLaunchPlan plan, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Entered.TrySetResult();
            return Result.Task;
        }
    }

    [Fact]
    public async Task StopCancelsPendingDesktopLaunchAndOnlyClearsDetachedState()
    {
        var catalog = WindowsAgents.Create(new IsolatedProbe { All = true }).Catalog;
        var launcher = new Launcher();
        await using var controller = new AgentSessionController(new(catalog, launcher));
        var request = new AgentLaunchRequest("t3-code", AgentLaunchMode.Desktop, ".");
        var pending = controller.StartAsync(request);
        await launcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var registration = launcher.Token.Register(() => launcher.Result.TrySetCanceled());
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentLaunchStatus.Cancelled, (await pending).Status);
        launcher.Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.Result.SetResult(new(AgentLaunchStatus.ExternalOpened));
        var opened = await controller.StartAsync(request);
        Assert.Equal(AgentLaunchStatus.ExternalOpened, opened.Status);
        Assert.False(controller.IsRunning);
        Assert.Null(controller.Session);
        await controller.StopAsync();
        Assert.False(controller.IsRunning);
        Assert.False(launcher.Token.IsCancellationRequested);
    }

    private sealed class Terminal : IAgentTerminalSession
    {
        public bool Disposed;
        public event Action<byte[]>? DataReceived { add { } remove { } }
        public event Action<int>? Exited { add { } remove { } }
        public void Write(byte[] data) { }
        public void Resize(int columns, int rows) { }
        public string GetRecentOutput(int maxChars) => "";
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingSelectionReplacesBothLiveAndLateSessions(bool late)
    {
        var launcher = new Launcher();
        var catalog = WindowsAgents.Create(new IsolatedProbe { Paths = [@"C:\Path\claude.exe"] }).Catalog;
        await using var controller = new AgentSessionController(new(catalog, launcher));
        var reasons = new List<AgentStopReason>();
        controller.Stopped += (reason, _, _) => reasons.Add(reason);
        var terminal = new Terminal();
        var first = controller.StartAsync(new("claude", AgentLaunchMode.EmbeddedTerminal, "."));
        await launcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!late)
        {
            launcher.Result.SetResult(new(AgentLaunchStatus.TerminalCreated, terminal));
            await first;
        }
        var second = controller.StartAsync(new("pi", AgentLaunchMode.EmbeddedTerminal, "."));
        if (late)
        {
            Assert.True(launcher.Token.IsCancellationRequested);
            launcher.Result.SetResult(new(AgentLaunchStatus.TerminalCreated, terminal));
            Assert.Equal(AgentLaunchStatus.Cancelled, (await first).Status);
        }
        Assert.Equal(AgentLaunchStatus.Unsupported, (await second).Status);
        Assert.True(terminal.Disposed);
        Assert.Null(controller.Session);
        Assert.Equal("pi", controller.Selection!.ProviderId);
        Assert.Equal(AgentStopReason.Replaced, reasons.Last());
    }

    [Fact]
    public async Task ConPtyReplaysEarlyExitAndReportsPlainOutput()
    {
        var launcher = new Launcher();
        await using var controller = new AgentSessionController(new(WindowsAgents.Create(new IsolatedProbe { All = true }).Catalog, launcher));
        var exited = new TaskCompletionSource<(int?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Stopped += (reason, code, detail) =>
        {
            if (reason == AgentStopReason.Exited) exited.TrySetResult((code, detail));
        };
        using var session = ConPtySession.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/q", "/c", "echo startup-error>CON & exit /b 7"], 80, 25);
        // Test runners may redirect stdout. Write to CON and attach the controller only after exit.
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code => done.TrySetResult(code);
        Assert.Equal(7, await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        launcher.Result.SetResult(new(AgentLaunchStatus.TerminalCreated, session));
        await controller.StartAsync(new("claude", AgentLaunchMode.EmbeddedTerminal, "."));
        var result = await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(7, result.Item1);
        Assert.Equal("startup-error", result.Item2);
    }

    [Fact]
    public async Task SharedStoreLayersEnvCommandAndExtraArgsIntoPlansAndConPty()
    {
        var root = Directory.CreateTempSubdirectory("jeek-shared-agents-");
        try
        {
            var sharedDir = Path.Combine(root.FullName, "shared", "Agents");
            var appFile = Path.Combine(root.FullName, "app", "Agents.json");
            var codexHome = Path.Combine(root.FullName, "MyCodex");
            var customCodex = Path.Combine(root.FullName, "custom-codex.exe");
            File.WriteAllText(customCodex, "");

            var sharedStore = SharedAgentConfigStore.Open(sharedDir);
            var editor = AgentConfigEditorState.Load(AgentRegistryConfig.Defaults, sharedStore.Load());
            var codex = editor.Providers.Single(p => p.Id == "codex");
            codex.Environment.Add(new EditableEnvironmentEntry { Key = "CODEX_HOME", Value = codexHome });
            var codexCli = codex.Surfaces.Single(s => s.Surface == AgentSurface.Terminal);
            codexCli.Command = customCodex;
            codexCli.ExtraArguments.AddRange(["--profile", "work"]);

            var customAcp = editor.AddCustomAcp("Team ACP");
            customAcp.Surfaces[0].Command = customCodex;
            customAcp.Surfaces[0].Arguments.AddRange(["serve", "--stdio"]);
            customAcp.Environment.Add(new EditableEnvironmentEntry { Key = "ACP_MODE", Value = "team" });

            Assert.Empty(editor.Validate());
            var overlay = editor.BuildOverlay();
            Assert.Equal(2, overlay.Providers.Length);
            sharedStore.Save(overlay);

            // Verify one file per agent + no spurious _settings.json + untouched file keeps timestamp on next save.
            var codexFile = sharedStore.GetProviderFilePath("codex");
            var acpFile = sharedStore.GetProviderFilePath("custom-acp");
            Assert.True(File.Exists(codexFile));
            Assert.True(File.Exists(acpFile));
            Assert.False(File.Exists(sharedStore.SettingsFilePath));
            var preservedTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(acpFile, preservedTime);
            // Syncthing conflict copies must be ignored on load and preserved on save.
            var conflictCopy = Path.Combine(sharedDir, "codex.sync-conflict-20260101-120000-ABC.json");
            File.WriteAllText(conflictCopy, "{ broken");
            var stampBefore = sharedStore.GetStamp();

            // Re-saving after editing only Codex leaves custom-acp.json mtime untouched for sync.
            codex.Environment.Add(new EditableEnvironmentEntry { Key = "EXTRA_VAR", Value = "1" });
            sharedStore.Save(editor.BuildOverlay());
            Assert.Equal(preservedTime, File.GetLastWriteTimeUtc(acpFile));
            Assert.True(File.Exists(conflictCopy));
            Assert.NotEqual(stampBefore, sharedStore.GetStamp());

            // App-level store overrides a second variable while preserving shared CODEX_HOME.
            var appStore = new JsonFileAgentConfigStore(appFile);
            appStore.Save(new AgentRegistryConfig
            {
                Providers = [new("codex", Environment: new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "https://example.invalid" })]
            });

            var probe = new IsolatedProbe { Paths = [customCodex] };
            var runtime = WindowsAgents.Create(probe, store: appStore, sharedStore: sharedStore);

            var codexPlan = await runtime.PlanAsync(new AgentLaunchRequest("codex", AgentLaunchMode.EmbeddedTerminal, root.FullName));
            Assert.NotNull(codexPlan?.Command);
            Assert.Equal(customCodex, codexPlan!.Command!.FileName);
            Assert.Contains("--no-alt-screen", codexPlan.Command.Arguments);
            Assert.Contains("--profile", codexPlan.Command.Arguments);
            Assert.Contains("work", codexPlan.Command.Arguments);
            Assert.Equal(codexHome, codexPlan.Command.Environment?["CODEX_HOME"]);
            Assert.Equal("https://example.invalid", codexPlan.Command.Environment?["OPENAI_BASE_URL"]);

            var acpPlan = await runtime.PlanAsync(new AgentLaunchRequest("custom-acp", AgentLaunchMode.Acp, root.FullName));
            Assert.NotNull(acpPlan?.Command);
            Assert.Equal(customCodex, acpPlan!.Command!.FileName);
            Assert.Equal(["serve", "--stdio"], acpPlan.Command.Arguments);
            Assert.Equal("team", acpPlan.Command.Environment?["ACP_MODE"]);

            // Global MCP target resolves %CODEX_HOME% from configured provider environment.
            var codexGlobalPath = runtime.Targets.Globals.Single(t => t.Id == "codex")
                .ResolvePath(McpConfigCatalog.GlobalConfigEnvironment.Isolated(root.FullName));
            Assert.Equal(Path.GetFullPath(Path.Combine(codexHome, "config.toml")), Path.GetFullPath(codexGlobalPath));

            // External terminal PowerShell env command properly sets CODEX_HOME.
            var psCmd = WindowsAgentLauncher.BuildPowerShellEnvCommand(codexPlan.Command);
            Assert.Contains("CODEX_HOME", psCmd);
            Assert.Contains(codexHome, psCmd);

            // ConPTY actually passes CODEX_HOME to the spawned child process.
            using var session = ConPtySession.Start(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/d", "/q", "/c", "echo %CODEX_HOME%>CON & exit /b 0"],
                120, 25, root.FullName,
                new Dictionary<string, string> { ["CODEX_HOME"] = codexHome });
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Exited += code => exited.TrySetResult(code);
            Assert.Equal(0, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains(codexHome, session.GetRecentOutput(500), StringComparison.OrdinalIgnoreCase);

            // Resetting Codex restores it to default, omits it from overlay, and deletes codex.json on save.
            var reloaded = AgentConfigEditorState.Load(AgentRegistryConfig.Defaults, sharedStore.Load());
            Assert.True(reloaded.ResetProvider(reloaded.Providers.Single(p => p.Id == "codex")));
            var afterReset = reloaded.BuildOverlay();
            Assert.DoesNotContain(afterReset.Providers, p => p.Id == "codex");
            Assert.Contains(afterReset.Providers, p => p.Id == "custom-acp");
            sharedStore.Save(afterReset);
            Assert.False(File.Exists(codexFile));
            Assert.True(File.Exists(acpFile));
        }
        finally { root.Delete(true); }
    }
}
