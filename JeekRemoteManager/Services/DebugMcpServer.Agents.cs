using JeekTools.Agents;
using McpConfigCatalog = JeekTools.Agents.McpConfigCatalog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Controls;
using JeekRemoteManager.Models;
using JeekRemoteManager.ViewModels;
using JeekTools;
using JeekRemoteManager.Views;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using ZLogger;

namespace JeekRemoteManager.Services;

/// <summary>AI agent probes: CLI location, workspaces, MCP configs, project links, panels and rendering.</summary>
internal static partial class DebugMcpServer
{
    private static async Task<JsonObject> AgentConfigOverrideCheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("jrm-agent-");
        try
        {
            var store = new JsonFileAgentConfigStore(Path.Combine(root.FullName, "Agents.json"));
            var defaults = store.LoadEffective();
            var missing = !File.Exists(store.FilePath) && defaults.ToJson() == AgentRegistryConfig.Defaults.ToJson();
            store.Save(new()
            {
                Providers = [
                    new("deepseek-harness", Surfaces: [new("terminal", Probe: new(Paths: [Environment.ProcessPath!]))]),
                    new("codex", "Override"), new("pi", Enabled: false),
                    new("probe", "Probe", [new("terminal", Probe: new(Paths: [Environment.ProcessPath!]),
                        Launch: new(Arguments: ["{workspace}"]))]),
                    new("hidden-probe", "Hidden Probe", [new("desktop", Probe: new(Paths: [Path.Combine(root.FullName, "missing.exe")]))],
                        HideWhenUnavailable: true)
                ],
                ProjectTargets = [new("probe", Path: ".probe/mcp.json"), new("deepseek-harness", Path: ".probe/patch.yml")],
                GlobalTargets = [
                    new("probe", Path: "%USERPROFILE%/probe.toml", Format: McpConfigCatalog.ConfigFormat.Toml),
                    new("hidden-probe", Path: "%USERPROFILE%/hidden-probe.json", RequiresProvider: "hidden-probe")
                ]
            });
            var errors = 0;
            var runtime = AgentCliCatalog.LoadRuntime(store.FilePath, _ => errors++);
            var panel = AgentCliCatalog.Discover(runtime: runtime);
            var probe = panel.Single(p => p.Id == "probe");
            var plan = await runtime.PlanAsync(new(probe.Id, AgentLaunchMode.EmbeddedTerminal, root.FullName));
            var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(root.FullName);
            var merged = errors == 0 && panel.Any(p => p.Id == "codex" && p.Label == "Override")
                && panel.All(p => p.Id != "pi") && panel.All(p => p.Id != "hidden-probe")
                && AgentMcpConfigCatalog.VisibleGlobalTargets(env, runtime).All(t => t.Id != "hidden-probe")
                && AgentCliCatalog.RunModesFor(probe).Count == 2
                && plan?.Command?.Arguments.Single() == root.FullName;
            var manager = new McpConfigManager("Probe", targets: runtime.Targets);
            var server = new McpServerDefinition("probe", new("adapter", []));
            manager.WriteProject(root.FullName, server, "probe", [".probe/mcp.json"]);
            manager.WriteGlobal(server, ["probe"], env);
            var written = McpConfigManager.ListWrittenTargetPaths(root.FullName, "probe", runtime.Targets.Projects)
                .SequenceEqual([".probe/mcp.json"])
                && McpConfigManager.ListGlobalTargets("probe", env, runtime.Targets.Globals).SequenceEqual(["probe"]);
            var harness = new AgentLaunchRequest("deepseek-harness", AgentLaunchMode.EmbeddedTerminal, root.FullName, server);
            var patch = Path.Combine(root.FullName, ".probe", "patch.yml");
            File.WriteAllText(patch, "- insert: !!js 'unmanaged'\n");
            var safe = (await runtime.PlanAsync(harness))?.Command?.Arguments.SequenceEqual(["web", "--port", "0"]) == true;
            File.Delete(patch);
            manager.WriteProject(root.FullName, server, "probe", [".probe/patch.yml"]);
            var managed = (await runtime.PlanAsync(harness))?.Command?.Arguments
                .SequenceEqual(["web", "--port", "0", "--patch", patch]) == true;
            var generated = File.ReadAllText(patch);
            foreach (var foreign in new[] { "- insert:\n    - config:\n        !!str serverName: probe",
                "- insert: !!js 'unmanaged'", "- insert: [" })
            {
                File.WriteAllText(patch, generated + foreign);
                safe &= (await runtime.PlanAsync(harness))?.Command?.Arguments.SequenceEqual(["web", "--port", "0"]) == true;
            }
            File.WriteAllText(store.FilePath, "{");
            var fallback = AgentCliCatalog.LoadRuntime(store.FilePath, _ => errors++);
            var recovered = errors == 1 && fallback.Catalog.Providers.Select(p => p.Descriptor.Id).Order()
                .SequenceEqual(defaults.Providers.Select(p => p.Id).Order());
            var ok = missing && merged && written && recovered && safe && managed;
            return ToolText($"{(ok ? "PASS" : "FAIL")} defaults={missing} overlay={merged} MCP={written} fallback={recovered} dshUnmanagedSkipped={safe} dshManagedLoaded={managed}",
                isError: !ok);
        }
        finally { root.Delete(true); }
    }

    private static async Task<JsonObject> AgentSharedConfigCheckAsync(JsonObject args)
    {
        var root = Directory.CreateTempSubdirectory("jrm-shared-agent-");
        try
        {
            var sharedDir = Path.Combine(root.FullName, "JeekTools", "Agents");
            var appPath = Path.Combine(root.FullName, "App", "Agents.json");
            var store = SharedAgentConfigStore.Open(sharedDir);
            var codexHome = Path.Combine(root.FullName, "CodexHome");
            var initialProvider = args["provider"]?.GetValue<string>() ?? "codex";
            var screenshotPath = args["screenshot_path"]?.GetValue<string>();

            var (uiSaved, uiError, viewProvidersCount, selectedAfterLoad) = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var (baseline, t3Ids) = WindowsAgents.LoadBaseline(discoverT3Acp: true);
                var isZh = Localizer.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
                var view = new JeekTools.Agents.Avalonia.AgentConfigView
                {
                    Strings = isZh ? JeekTools.Agents.Avalonia.AgentConfigStrings.ZhCn : JeekTools.Agents.Avalonia.AgentConfigStrings.English
                };
                view.Load(store, baseline, t3Ids, defaultDiscoverT3Acp: true, AgentCliCatalog.ResolveDetectedExecutablePath, initialProvider);

                var codex = view.State!.Providers.Single(p => p.Id.Equals("codex", StringComparison.OrdinalIgnoreCase));
                codex.Environment.Add(new EditableEnvironmentEntry { Key = "CODEX_HOME", Value = codexHome });
                codex.Surfaces.Single(s => s.Surface == AgentSurface.Terminal).ExtraArguments.Add("--profile");
                codex.Surfaces.Single(s => s.Surface == AgentSurface.Terminal).ExtraArguments.Add("shared-test");

                var customAcp = view.State.AddCustomAcp("Probe ACP");
                customAcp.Surfaces[0].Command = Environment.ProcessPath!;
                customAcp.Surfaces[0].Arguments.Add("--probe-acp");
                customAcp.Environment.Add(new EditableEnvironmentEntry { Key = "PROBE_TOKEN", Value = "ok" });

                var customApi = view.State.AddCustomApi("Probe API");
                customApi.Surfaces[0].Api!.BaseUrl = "https://api.deepseek.com/v1";
                customApi.Surfaces[0].Api!.ApiKeyEnv = "DEEPSEEK_API_KEY";
                customApi.Surfaces[0].Api!.Model = "deepseek-chat";
                customApi.Surfaces[0].Api!.Models.Add("deepseek-reasoner");

                view.SelectProvider(view.State.Providers.FirstOrDefault(p => p.Id.Equals(initialProvider, StringComparison.OrdinalIgnoreCase)) ?? codex);

                Window? previewWin = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(screenshotPath))
                    {
                        previewWin = new Window
                        {
                            Title = view.Strings.DialogTitle,
                            Width = 920,
                            Height = 640,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                            Content = view
                        };
                        previewWin.Show();
                        await Task.Delay(250);
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(screenshotPath))!);
                        var pixelSize = new Avalonia.PixelSize((int)Math.Ceiling(previewWin.Bounds.Width), (int)Math.Ceiling(previewWin.Bounds.Height));
                        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(pixelSize, new Avalonia.Vector(96, 96));
                        rtb.Render(previewWin);
                        using var fs = File.Create(screenshotPath);
                        rtb.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    }

                    var saved = view.TrySave(out var err);
                    return (saved, err, view.State.Providers.Count, view.SelectedProvider?.Id ?? "");
                }
                finally
                {
                    previewWin?.Close();
                }
            });

            var savedOverlay = store.Load();
            var perAgentFilesOk = File.Exists(store.GetProviderFilePath("codex"))
                && File.Exists(store.GetProviderFilePath("custom-acp"))
                && File.Exists(store.GetProviderFilePath("custom-api"))
                && !File.Exists(store.SettingsFilePath)
                && Directory.GetFiles(sharedDir, "*.json").Length == 3;
            var minimal = perAgentFilesOk
                && savedOverlay.Providers.Length == 3
                && savedOverlay.Providers.Any(p => p.Id == "codex" && p.Environment?.GetValueOrDefault("CODEX_HOME") == codexHome)
                && savedOverlay.Providers.Any(p => p.Id == "custom-acp")
                && savedOverlay.Providers.Any(p => p.Id == "custom-api");

            var runtime = AgentCliCatalog.LoadRuntime(appPath, _ => { }, discoverT3Acp: false, sharedStore: store);
            var acpPlan = await runtime.PlanAsync(new AgentLaunchRequest("custom-acp", AgentLaunchMode.Acp, root.FullName));
            var acpOk = acpPlan?.Command is { } acpCmd
                && acpCmd.FileName == Environment.ProcessPath
                && acpCmd.Arguments.SequenceEqual(["--probe-acp"])
                && acpCmd.Environment?.GetValueOrDefault("PROBE_TOKEN") == "ok";

            var codexGlobalPath = runtime.Targets.Globals.Single(t => t.Id == "codex").ResolvePath();
            var mcpHomeOk = string.Equals(Path.GetFullPath(codexGlobalPath), Path.GetFullPath(Path.Combine(codexHome, "config.toml")), StringComparison.OrdinalIgnoreCase);

            // Verify ConPTY child process receives configured CODEX_HOME.
            var conPtyEnvOk = false;
            using (var session = JeekTools.Agents.Windows.Terminal.ConPtySession.Start(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/d", "/q", "/c", "echo %CODEX_HOME%>CON & exit /b 0"],
                120, 25, root.FullName,
                new Dictionary<string, string> { ["CODEX_HOME"] = codexHome }))
            {
                var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Exited += code => done.TrySetResult(code);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
                conPtyEnvOk = session.GetRecentOutput(500).Contains(codexHome, StringComparison.OrdinalIgnoreCase);
            }

            var ok = uiSaved && minimal && acpOk && mcpHomeOk && conPtyEnvOk;
            return ToolText(
                $"{(ok ? "PASS" : "FAIL")} uiSaved={uiSaved} err={uiError ?? "none"} providers={viewProvidersCount} selected={selectedAfterLoad} perAgentFiles={perAgentFilesOk} minimalOverlay={minimal} customAcpPlan={acpOk} codexMcpHome={mcpHomeOk} conPtyEnv={conPtyEnvOk} defaultSharedDir={SharedAgentConfigStore.DefaultDirectory}",
                isError: !ok);
        }
        finally { root.Delete(true); }
    }

    private static async Task<JsonObject> AiPanelLifecycleCheckAsync()
    {
        TabItem? firstTab = null;
        TabItem? secondTab = null;
        AgentCliPanelViewModel? closedViewModel = null;
        try
        {
            var setup = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("MainWindow is not available.");

                firstTab = main.DebugCreateTerminalTabForLifecycleProbe();
                var firstView = (TerminalView)firstTab.Content!;
                firstView.ToggleAiPanel();
                closedViewModel = firstView.AiViewModel
                                  ?? throw new InvalidOperationException("AI view model was not created.");
                var closeTask = firstView.CloseAiPanelAsync();
                var detached = !firstView.IsAiPanelOpen
                               && firstView.AiViewModel is null
                               && firstView.DebugAiPanelOrNull is null;

                secondTab = main.DebugCreateTerminalTabForLifecycleProbe();
                var secondView = (TerminalView)secondTab.Content!;
                var freshTabClosed = !secondView.IsAiPanelOpen
                                     && secondView.AiViewModel is null
                                     && !secondView.HasAiPanel
                                     && !secondView.HasFileBrowserPanel
                                     && !secondView.HasMonitorPanel;
                return (closeTask, detached, freshTabClosed);
            });

            await setup.closeTask;
            var disposedViewModel = closedViewModel
                                    ?? throw new InvalidOperationException("AI view model was not captured.");
            var passed = setup.detached
                         && setup.freshTabClosed
                         && disposedViewModel.IsDisposed
                         && !disposedViewModel.IsRunning
                         && !disposedViewModel.HasEmbeddedSession;
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: AI panel close releases its runtime.\n"
                + $"detached={setup.detached}\n"
                + $"disposed={disposedViewModel.IsDisposed}\n"
                + $"running={disposedViewModel.IsRunning}\n"
                + $"embeddedSession={disposedViewModel.HasEmbeddedSession}\n"
                + $"freshTabClosed={setup.freshTabClosed}",
                isError: !passed);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is Views.MainWindow main)
                {
                    if (secondTab is not null)
                        main.CloseTerminalSession(secondTab);
                    if (firstTab is not null)
                        main.CloseTerminalSession(firstTab);
                }
                return true;
            });
        }
    }

    private static async Task<JsonObject> AiPanelAutoOpenCheckAsync()
    {
        TabItem? firstTab = null;
        TabItem? secondTab = null;
        bool? original = null;
        Task? closeFirst = null;
        Task? closeSecond = null;
        try
        {
            var result = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main
                    || main.DataContext is not MainWindowViewModel mainVm)
                    throw new InvalidOperationException("MainWindow is not available.");

                original = mainVm.AiAutoOpenPanel;
                mainVm.AiAutoOpenPanel = false;

                firstTab = main.DebugCreateTerminalTabForLifecycleProbe();
                var firstView = (TerminalView)firstTab.Content!;
                firstView.ToggleAiPanel();
                var firstVm = firstView.AiViewModel
                              ?? throw new InvalidOperationException("AI view model was not created.");
                var toggleKeepsOff = !mainVm.AiAutoOpenPanel && !firstVm.AutoOpenPanel;

                secondTab = main.DebugCreateTerminalTabForLifecycleProbe();
                var secondView = (TerminalView)secondTab.Content!;
                secondView.ToggleAiPanel();
                var secondVm = secondView.AiViewModel
                               ?? throw new InvalidOperationException("Second AI view model was not created.");

                firstVm.AutoOpenPanel = true;
                var writesThrough = mainVm.AiAutoOpenPanel && secondVm.AutoOpenPanel;
                // Machine-local: the value lands in the machine settings file, never the roaming one.
                var persisted = JsonNode.Parse(File.ReadAllText(SettingsService.DefaultMachineSettingsPath))
                    ?["AiAutoOpenPanel"]?.GetValue<bool>() == true;

                closeFirst = firstView.CloseAiPanelAsync();
                var closeKeepsOn = mainVm.AiAutoOpenPanel;
                secondVm.AutoOpenPanel = false;
                var turnsOff = !mainVm.AiAutoOpenPanel && !firstVm.AutoOpenPanel;
                closeSecond = secondView.CloseAiPanelAsync();

                return (toggleKeepsOff, writesThrough, persisted, closeKeepsOn, turnsOff);
            });

            var passed = result.toggleKeepsOff && result.writesThrough && result.persisted
                         && result.closeKeepsOn && result.turnsOff;
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: AI panel auto-open option is global and independent of toggling.\n"
                + $"toggleKeepsOff={result.toggleKeepsOff}\n"
                + $"writesThrough={result.writesThrough}\n"
                + $"persisted={result.persisted}\n"
                + $"closeKeepsOn={result.closeKeepsOn}\n"
                + $"turnsOff={result.turnsOff}\n"
                + $"original={original}",
                isError: !passed);
        }
        finally
        {
            if (closeFirst is not null)
                await closeFirst;
            if (closeSecond is not null)
                await closeSecond;
            await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is Views.MainWindow main)
                {
                    if (original is { } value && main.DataContext is MainWindowViewModel mainVm)
                        mainVm.AiAutoOpenPanel = value;
                    if (secondTab is not null)
                        main.CloseTerminalSession(secondTab);
                    if (firstTab is not null)
                        main.CloseTerminalSession(firstTab);
                }
                return true;
            });
        }
    }

    private static async Task<JsonObject> AiPanelCompactLayoutCheckAsync()
    {
        TabItem? tab = null;
        Task? close = null;
        (string? Provider, AgentCliRunMode RunMode, AgentCliRunMode GrokRunMode, bool Hide, double Width)? saved = null;
        try
        {
            var results = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main
                    || main.DataContext is not MainWindowViewModel mainVm)
                    throw new InvalidOperationException("MainWindow is not available.");

                saved = (mainVm.AiProvider, mainVm.AiRunMode, mainVm.AiGrokRunMode,
                    mainVm.AiHideSshTerminal, mainVm.AiPanelWidth);
                mainVm.AiHideSshTerminal = false;

                tab = main.DebugCreateTerminalTabForLifecycleProbe();
                main.DebugSelectTab(tab);
                var view = (TerminalView)tab.Content!;
                view.ToggleAiPanel();
                var vm = view.AiViewModel
                         ?? throw new InvalidOperationException("AI view model was not created.");
                // Mode switches below must not launch anything; the panel's auto-start is
                // posted, so it sees this flag too.
                vm.DebugSuppressLaunch = true;

                static bool IsExternalMode(AgentCliRunMode m) =>
                    m is not (AgentCliRunMode.Cli or AgentCliRunMode.Acp or AgentCliRunMode.Api);

                vm.SelectedProvider = vm.Providers.FirstOrDefault(p =>
                                          AgentCliCatalog.RunModesFor(p) is var modes
                                          && modes.Contains(AgentCliRunMode.Cli)
                                          && modes.Any(m => IsExternalMode(m)
                                                            && p.SurfaceFor(m)?.IsAvailable == true))
                                      ?? vm.Providers.FirstOrDefault(p =>
                                          AgentCliCatalog.RunModesFor(p) is var modes
                                          && modes.Contains(AgentCliRunMode.Cli)
                                          && modes.Any(IsExternalMode))
                                      ?? throw new InvalidOperationException(
                                          "No agent offers both CLI and an external mode.");
                AgentCliRunModeOption Option(Func<AgentCliRunMode, bool> match) =>
                    vm.RunModeOptions.First(o => match(o.Mode));
                bool InHost(string name) => view.DebugAiPanel.Parent is Border border && border.Name == name;

                var checks = new List<(string Name, bool Ok, string Detail)>();
                void Check(string name, bool ok, string detail = "") => checks.Add((name, ok, detail));

                vm.SelectedRunModeOption = Option(m => m == AgentCliRunMode.Cli);
                main.UpdateLayout();
                var sideWidth = mainVm.AiPanelWidth;
                Check("CLI uses the side column",
                    !view.IsAiPanelCompact && vm.ShowPanelBody && InHost("AiPanelHost") && view.AiColumnWidth > 0,
                    $"column={view.AiColumnWidth:0}");

                vm.HideSshTerminal = true;
                Check("CLI can hide the SSH terminal", view.IsSshTerminalHidden && !view.IsTerminalAreaVisible);

                var external = vm.RunModeOptions.FirstOrDefault(o =>
                                   IsExternalMode(o.Mode)
                                   && vm.SelectedProvider.SurfaceFor(o.Mode)?.IsAvailable == true)
                               ?? Option(IsExternalMode);
                vm.SelectedRunModeOption = external;
                main.UpdateLayout();
                Check($"{external.Label} uses the compact bar",
                    view.IsAiPanelCompact && !vm.ShowPanelBody && InHost("AiBarHost") && view.AiColumnWidth == 0,
                    $"column={view.AiColumnWidth:0}");
                Check("compact bar is header height",
                    view.AiBarHeight > 0 && Math.Abs(view.AiBarHeight - view.DebugAiPanel.DebugHeaderHeight) < 1,
                    $"bar={view.AiBarHeight:0.#} header={view.DebugAiPanel.DebugHeaderHeight:0.#}");
                Check("compact bar keeps the SSH terminal visible",
                    !view.IsSshTerminalHidden && view.IsTerminalAreaVisible && vm.HideSshTerminal);
                Check("compact bar hides the hide-terminal option", !vm.ShowHideSshTerminalOption);
                Check("compact bar puts the hint on the status tooltip",
                    vm.StatusToolTip.Contains(vm.ExternalHintText, StringComparison.Ordinal));
                Check("compact bar keeps the side width", Math.Abs(mainVm.AiPanelWidth - sideWidth) < 0.5,
                    $"before={sideWidth:0} after={mainVm.AiPanelWidth:0}");

                vm.HideSshTerminal = false;
                vm.SelectedRunModeOption = Option(m => m == AgentCliRunMode.Cli);
                main.UpdateLayout();
                Check("back to CLI restores the side column",
                    !view.IsAiPanelCompact && vm.ShowPanelBody && InHost("AiPanelHost")
                    && Math.Abs(view.AiColumnWidth - sideWidth) < 1,
                    $"column={view.AiColumnWidth:0} remembered={sideWidth:0}");

                vm.SelectedRunModeOption = external;
                close = view.CloseAiPanelAsync();
                Check("closing from the bar tears down the bar and releases the panel",
                    !view.IsAiPanelCompact && !view.HasAiPanel && view.DebugAiPanelOrNull is null);

                return checks;
            });

            var passed = results.All(c => c.Ok);
            var text = new StringBuilder(
                $"{(passed ? "PASS" : "FAIL")}: AI panel shrinks to a header bar for external agents.\n");
            foreach (var (name, ok, detail) in results)
                text.Append(ok ? "  ok   " : "  FAIL ").Append(name)
                    .Append(detail.Length > 0 ? $" ({detail})" : "").Append('\n');
            return ToolText(text.ToString(), isError: !passed);
        }
        finally
        {
            if (close is not null)
                await close;
            await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is Views.MainWindow main)
                {
                    if (saved is { } value && main.DataContext is MainWindowViewModel mainVm)
                    {
                        mainVm.AiProvider = value.Provider;
                        mainVm.AiRunMode = value.RunMode;
                        mainVm.AiGrokRunMode = value.GrokRunMode;
                        mainVm.AiHideSshTerminal = value.Hide;
                        mainVm.AiPanelWidth = value.Width;
                    }
                    if (tab is not null)
                        main.CloseTerminalSession(tab);
                }
                return true;
            });
        }
    }

    private static async Task<JsonObject> AiRuntimeSnapshotAsync()
    {
        var text = await OnUiAsync(() =>
        {
            if (Desktop?.MainWindow is not Views.MainWindow main)
                return "MainWindow is not available.";

            var tabs = main.FindControl<TabControl>("RightTabs");
            if (tabs is null)
                return "RightTabs not found.";

            var sb = new StringBuilder();
            var index = 0;
            var found = 0;
            foreach (var item in tabs.Items)
            {
                if (item is not TabItem { Content: TerminalView terminal })
                {
                    index++;
                    continue;
                }

                found++;
                var selected = ReferenceEquals(tabs.SelectedItem, item);
                var ai = terminal.AiViewModel;
                sb.AppendLine($"--- terminal tab[{index}] selected={selected} connected={terminal.IsTerminalConnected} ---");
                sb.AppendLine($"source={terminal.SourcePath}");
                sb.AppendLine($"sessionNumber={terminal.SessionNumber}");
                sb.AppendLine(
                    $"aiCommand exec={terminal.AiCommandExecutionCount} complete={terminal.AiCommandCompletionCount} "
                    + $"running={terminal.IsAiCommandRunning} lockAvailable={terminal.IsCommandLockAvailable} "
                    + $"payloadRunning={terminal.IsTerminalCommandRunning}");
                if (ai is null)
                {
                    sb.AppendLine("AiViewModel: null (panel not opened yet)");
                }
                else
                {
                    sb.AppendLine(
                        $"cliProvider={ai.SelectedProvider.Label} available={ai.SelectedProvider.IsAvailable} "
                        + $"running={ai.IsRunning} embedded={ai.HasEmbeddedSession} "
                        + $"runMode={ai.RunMode} hideSshTerminal={ai.HideSshTerminal} "
                        + $"installing={ai.IsInstalling}");
                    sb.AppendLine(
                        $"terminalVisible={terminal.IsTerminalAreaVisible} "
                        + $"sshTerminalHidden={terminal.IsSshTerminalHidden} "
                        + $"loginInputPending={terminal.IsLoginManualInputPending}");
                    sb.AppendLine($"status={ai.StatusText}");
                    sb.AppendLine($"workspace={ai.WorkingDirectory}");
                    sb.AppendLine($"mcpPipe={ProductMcpServer.PipeName}");
                    // Session attach state (TabControl unload/reload wiring).
                    sb.AppendLine($"outputStats={terminal.DebugAiOutputStats ?? "(n/a)"}");
                    sb.AppendLine($"headerHeight={terminal.DebugAiHeaderHeight?.ToString("0.#") ?? "(n/a)"}");
                }

                index++;
            }

            if (found == 0)
                sb.AppendLine("No TerminalView tabs are open.");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static async Task<JsonObject> AiCliCtrlCCheckAsync()
    {
        TabControl? tabs = null;
        object? originalSelection = null;
        TabItem? probeTab = null;
        TerminalView? probeView = null;

        try
        {
            await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("MainWindow is not available.");

                tabs = main.FindControl<TabControl>("RightTabs")
                       ?? throw new InvalidOperationException("RightTabs not found.");
                originalSelection = tabs.SelectedItem;
                probeView = new TerminalView();
                probeView.DebugPrepareLoadedFocusCompetitor();
                probeTab = new TabItem { Header = "Ctrl+C probe", Content = probeView };
                tabs.Items.Add(probeTab);
                tabs.SelectedItem = probeTab;
                return true;
            });

            await Task.Delay(75);

            var (withSelection, withoutSelection) = await OnUiAsync(() =>
            {
                var panel = probeView!.DebugAiPanel;
                panel.DebugFeedCliText("jrm-ctrl-c-probe");
                return (panel.DebugPressCtrlCOnCli(selectVisibleText: true),
                        panel.DebugPressCtrlCOnCli(selectVisibleText: false));
            });

            // The terminal marks handled key events itself, so the outcome is judged
            // by what was copied and what reached the CLI input stream: Ctrl+C must
            // never send bytes (0x03 would interrupt the CLI), selection or not.
            var passed = withSelection.Contains("copiedText=jrm-ctrl-c-probe", StringComparison.Ordinal)
                         && withSelection.Contains("userInputHex=(none)", StringComparison.Ordinal)
                         && withoutSelection.Contains("copiedText=(none)", StringComparison.Ordinal)
                         && withoutSelection.Contains("userInputHex=(none)", StringComparison.Ordinal);
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: AI CLI Ctrl+C copies the selection and never reaches the CLI.\n"
                + $"withSelection: {withSelection}\nwithoutSelection: {withoutSelection}",
                isError: !passed);
        }
        finally
        {
            if (tabs is not null)
            {
                await OnUiAsync(() =>
                {
                    if (originalSelection is not null && tabs.Items.Contains(originalSelection))
                        tabs.SelectedItem = originalSelection;
                    else if (tabs.Items.Count > 0)
                        tabs.SelectedIndex = 0;

                    if (probeTab is not null)
                        tabs.Items.Remove(probeTab);
                    probeView?.Close();
                    return true;
                });
            }
        }
    }

    /// <summary>
    /// Persistent AI panel probe for terminal-rendering bugs: "open" adds a local
    /// terminal tab with the AI panel started (embedded CLI, no SSH connection),
    /// "status" reports feed/scroll state plus the visible viewport text, and
    /// "close" removes the tab. The tab stays open across calls so long-running
    /// CLI sessions can be inspected with get_value / screenshot between calls.
    /// </summary>
    private static async Task<JsonObject> AiRenderProbeAsync(JsonObject args)
    {
        var action = args["action"]?.GetValue<string>() ?? "status";
        switch (action)
        {
            case "open":
                {
                    var text = await OnUiAsync(() =>
                    {
                        if (Desktop?.MainWindow is not Views.MainWindow main)
                            throw new InvalidOperationException("MainWindow is not available.");
                        if (_renderProbeView is not null)
                            return "already open";

                        var tabs = main.FindControl<TabControl>("RightTabs")
                                   ?? throw new InvalidOperationException("RightTabs not found.");
                        _renderProbeView = new TerminalView();
                        _renderProbeTab = new TabItem { Header = "AI render probe", Content = _renderProbeView };
                        tabs.Items.Add(_renderProbeTab);
                        tabs.SelectedItem = _renderProbeTab;
                        return "opened";
                    });
                    if (text == "opened")
                    {
                        var requestedProvider = args["provider"]?.GetValue<string>();
                        // Let the tab load before opening the AI panel (auto-starts the CLI/ACP).
                        await Task.Delay(200);
                        await OnUiAsync(() =>
                        {
                            _renderProbeView?.ToggleAiPanel();
                            if (!string.IsNullOrWhiteSpace(requestedProvider)
                                && _renderProbeView?.AiViewModel is { } vm
                                && AgentCliDescriptor.Preferred(vm.Providers, requestedProvider) is { } match)
                            {
                                vm.SelectedProvider = match;
                            }
                            return true;
                        });
                    }

                    return ToolText(text);
                }

            case "prompt":
                {
                    var promptText = args["prompt"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(promptText))
                        throw new ArgumentException("prompt is required.");
                    var session = await OnUiAsync(() => _renderProbeView?.AiViewModel?.EmbeddedAcpSession)
                        ?? throw new InvalidOperationException("No active ACP session in probe tab.");
                    var turn = await session.SendPromptAsync([JeekTools.Agents.Acp.AcpPromptContent.FromText(promptText)]);
                    return ToolText($"stopReason={turn.StopReason} error={turn.ErrorMessage ?? ""} items={session.Snapshot.Items.Count}");
                }

            case "close":
                return ToolText(await OnUiAsync(() =>
                {
                    if (Desktop?.MainWindow is not Views.MainWindow main || _renderProbeView is null)
                        return "not open";
                    var tabs = main.FindControl<TabControl>("RightTabs");
                    if (tabs is not null && _renderProbeTab is not null)
                        tabs.Items.Remove(_renderProbeTab);
                    _renderProbeView.Close();
                    _renderProbeView = null;
                    _renderProbeTab = null;
                    return "closed";
                }));

            case "hide":
                {
                    var closeTask = await OnUiAsync(() =>
                        _renderProbeView?.CloseAiPanelAsync());
                    if (closeTask is null)
                        return ToolText("not open");

                    await closeTask;
                    return ToolText(await OnUiAsync(() =>
                        $"panelOpen={_renderProbeView?.IsAiPanelOpen == true} "
                        + $"viewModelAttached={_renderProbeView?.AiViewModel is not null}"));
                }

            default:
                {
                    return ToolText(await OnUiAsync(() =>
                    {
                        if (_renderProbeView is null)
                            return "not open";
                        var panel = _renderProbeView.DebugAiPanel;
                        var vm = _renderProbeView.AiViewModel;
                        var acp = vm?.EmbeddedAcpSession?.Snapshot;
                        var acpInfo = acp is null
                            ? ""
                            : $"\nacp: connected={acp.IsConnected} busy={acp.IsBusy} sessionId={acp.SessionId} "
                              + $"title={acp.AgentTitle} configs={string.Join(",", acp.ConfigOptions.Select(c => $"{c.Id}={c.CurrentValue}({c.Options.Count})"))} "
                              + $"commands={acp.AvailableCommands.Count} items={acp.Items.Count} usage={acp.Usage?.Used ?? 0}/{acp.Usage?.Size ?? 0}";
                        return $"provider={vm?.SelectedProvider.Label} mode={vm?.RunMode} running={vm?.IsRunning} "
                               + $"status={vm?.StatusText}{acpInfo}\ncapture={vm?.CaptureFilePath ?? "(off)"}\n"
                               + $"stats: {panel.DebugOutputStats}\n--- visible ---\n{panel.DebugVisibleText}";
                    }));
                }
        }
    }

    private static bool HasPortableLauncher(string project)
    {
        var path = Path.Combine(project, AgentMcpConfigCatalog.ProjectLauncherFileName);
        if (!File.Exists(path)) return false;
        var launcher = File.ReadAllText(path);
        return launcher.Contains("%LocalAppData%", StringComparison.Ordinal)
            && launcher.Contains(AgentMcpConfigCatalog.ProjectLauncherMarker, StringComparison.Ordinal)
            && !launcher.Contains("--app", StringComparison.Ordinal)
            && !launcher.Contains(Environment.UserName, StringComparison.Ordinal);
    }

    private static bool HasPortableEntry(JsonObject? entry, string? connection) =>
        entry?["command"]?.GetValue<string>() == "cmd"
        && entry["cwd"]?.GetValue<string>() == "."
        && entry["url"] is null && entry["port"] is null && entry["token"] is null
        && entry["args"] is JsonArray args
        && args.Select(node => node?.GetValue<string>()).SequenceEqual(
            AgentMcpConfigCatalog.AdapterLaunch.PortableProject(connection, AgentWorkspaceLink.AdapterInstanceId).Arguments);

    private static bool HasPortableToml(string text, string server, bool connection) =>
        text.Contains($"[mcp_servers.{server}]", StringComparison.Ordinal)
        && text.Contains("command = \"cmd\"", StringComparison.Ordinal)
        && text.Contains(AgentMcpConfigCatalog.ProjectLauncherFileName, StringComparison.Ordinal)
        && text.Contains("--connection", StringComparison.Ordinal) == connection
        && PortableArgsPinThisInstance(text)
        && !text.Contains(Environment.UserName, StringComparison.Ordinal);

    private static bool DocumentsApplicationControl(string text) =>
        text.Contains("whole application", StringComparison.Ordinal)
        && text.Contains("connection_list", StringComparison.Ordinal);

    /// <summary>
    /// End-to-end check of <see cref="AgentProjectLink"/> against a throwaway project folder:
    /// link (merging into pre-existing agent files), refresh with a new endpoint (no duplicate
    /// blocks, URL rotated), then unlink (project content restored). With <c>panel: true</c> it
    /// also drives the live AI panel view model from the open ai_render_probe tab.
    /// </summary>
    private static async Task<JsonObject> AgentProjectLinkCheckAsync(JsonObject args)
    {
        var keep = args["keep"]?.GetValue<bool>() ?? false;
        var usePanel = args["panel"]?.GetValue<bool>() ?? false;

        var root = Path.Combine(Path.GetTempPath(), "jrm-link-check-" + Guid.NewGuid().ToString("N")[..8]);
        var project = Path.Combine(root, "my-project");
        var workspace = Path.Combine(root, "workspace");
        const string server = "jrm-remote-vps-bwg";

        var report = new StringBuilder();
        var failures = new List<string>();

        void Check(string name, bool ok)
        {
            report.AppendLine($"{(ok ? "ok  " : "FAIL")}: {name}");
            if (!ok)
                failures.Add(name);
        }

        static int CountOccurrences(string text, string needle)
        {
            var count = 0;
            var index = 0;
            while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        try
        {
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(Path.Combine(project, ".codex"));

            // Seed the project the way a real repository looks before linking.
            File.WriteAllText(Path.Combine(project, "AGENTS.md"), "# My project\n\nProject rules stay here.\n");
            File.WriteAllText(
                Path.Combine(project, ".mcp.json"),
                "{\n  \"mcpServers\": {\n    \"other\": { \"type\": \"http\", \"url\": \"http://example/other\" }\n  }\n}\n");
            File.WriteAllText(Path.Combine(project, ".codex", "config.toml"), "model = \"gpt-5\"\n");

            var link = new AgentWorkspaceLink(
                workspace, "vps/bwg", "vps/bwg", "bwg", "SSH", "root@10.0.0.1:22");
            Check("MCP server name is per-connection", link.ProjectMcpServerName == server);

            AgentProjectLink.WriteInto(link, project);

            var agentsMd = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            var codexToml = File.ReadAllText(Path.Combine(project, ".codex", "config.toml"));
            var grokToml = File.ReadAllText(Path.Combine(project, ".grok", "config.toml"));
            var mcpJson = File.ReadAllText(Path.Combine(project, ".mcp.json"));

            Check("AGENTS.md keeps the project's own text", agentsMd.Contains("Project rules stay here.", StringComparison.Ordinal));
            Check("AGENTS.md gains the reference block", agentsMd.Contains("BEGIN JeekRemoteManager link: vps/bwg", StringComparison.Ordinal));
            Check("reference block names the MCP server", agentsMd.Contains(server, StringComparison.Ordinal));
            Check(
                "reference block points at the portable workspace doc",
                agentsMd.Contains(
                    AgentProjectLink.PortableWorkspaceAgentsPath("vps/bwg"),
                    StringComparison.Ordinal)
                && agentsMd.Contains("%LocalAppData%", StringComparison.Ordinal)
                && !agentsMd.Contains(Environment.UserName, StringComparison.Ordinal));
            foreach (var include in AgentMcpConfigCatalog.ContextIncludeFiles)
            {
                var includePath = Path.Combine(project, include);
                Check(
                    $"{include} includes AGENTS.md",
                    File.Exists(includePath)
                    && File.ReadAllText(includePath).Contains(
                        AgentMcpConfigCatalog.ContextIncludeBody,
                        StringComparison.Ordinal));
            }
            Check(".mcp.json keeps the project's own server", mcpJson.Contains("\"other\"", StringComparison.Ordinal));
            Check(".mcp.json pins the portable stdio launcher without credentials",
                HasPortableEntry(JsonNode.Parse(mcpJson)?["mcpServers"]?[server] as JsonObject, "vps/bwg")
                && mcpJson.Contains("\"stdio\"", StringComparison.Ordinal)
                && mcpJson.Contains("--connection", StringComparison.Ordinal)
                && PortableArgsPinThisInstance(mcpJson)
                && !mcpJson.Contains(Environment.UserName, StringComparison.Ordinal));
            Check("Cordis patch links the portable adapter", CordisPatch.ContainsManagedServer(
                Path.Combine(project, ".dsh", "mcp.patch.yml"), server));
            Check(".codex/config.toml keeps existing keys", codexToml.Contains("model = \"gpt-5\"", StringComparison.Ordinal));
            Check(".codex/config.toml pins the portable launcher", HasPortableToml(codexToml, server, connection: true));
            Check(".codex pre-approves remote MCP tools", codexToml.Contains("default_tools_approval_mode = \"approve\"", StringComparison.Ordinal));
            Check(".grok/config.toml pins the portable launcher", HasPortableToml(grokToml, server, connection: true));
            Check("portable launcher expands LocalAppData and is not a worktree pin", HasPortableLauncher(project));

            // Every catalog config must be written, and each JSON one under the root key its
            // agent actually reads.
            foreach (var target in AgentMcpConfigCatalog.All)
            {
                var targetPath = target.ResolvePath(project);
                if (target.Format != McpConfigCatalog.ConfigFormat.Json)
                {
                    Check($"{target.RelativePath} written", File.Exists(targetPath));
                    continue;
                }

                Check(
                    $"{target.RelativePath} holds the entry under \"{target.JsonRootKey}\"",
                    File.Exists(targetPath)
                    && TryParseJsonObject(File.ReadAllText(targetPath))
                        ?[target.JsonRootKey!]?[server] is JsonObject);
            }
            // Writing again must replace the block in place, not append a second copy.
            AgentProjectLink.WriteInto(link with { Target = "root@10.0.0.2:22" }, project);

            agentsMd = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            codexToml = File.ReadAllText(Path.Combine(project, ".codex", "config.toml"));
            mcpJson = File.ReadAllText(Path.Combine(project, ".mcp.json"));

            var subset = new[] { ".mcp.json", ".grok/config.toml" };
            AgentProjectLink.WriteInto(link, project, subset);
            Check(
                "selective write keeps only chosen connection agents",
                AgentProjectLink.ListWrittenTargetPaths(project, server).SequenceEqual(subset)
                && !Directory.Exists(Path.Combine(project, ".cursor"))
                && !Directory.Exists(Path.Combine(project, ".agents")));
            AgentProjectLink.WriteInto(link, project);

            Check("rewriting does not duplicate the markdown block", CountOccurrences(agentsMd, "BEGIN JeekRemoteManager link: vps/bwg") == 1);
            Check("rewriting does not duplicate the TOML block", CountOccurrences(codexToml, $"[mcp_servers.{server}]") == 1);
            Check("rewriting updates the block from the connection",
                agentsMd.Contains("root@10.0.0.2:22", StringComparison.Ordinal));
            Check("rewriting keeps the project's own server", mcpJson.Contains("\"other\"", StringComparison.Ordinal));

            AgentProjectLink.RemoveFrom(link, project);

            agentsMd = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            codexToml = File.ReadAllText(Path.Combine(project, ".codex", "config.toml"));
            mcpJson = File.ReadAllText(Path.Combine(project, ".mcp.json"));

            Check("removal takes the markdown block out", !agentsMd.Contains("JeekRemoteManager link", StringComparison.Ordinal));
            Check("removal keeps the project's own text", agentsMd.Contains("Project rules stay here.", StringComparison.Ordinal));
            Check("removal takes the TOML block out", !codexToml.Contains(server, StringComparison.Ordinal) && codexToml.Contains("model = \"gpt-5\"", StringComparison.Ordinal));
            Check("removal takes the MCP entry out", !mcpJson.Contains(server, StringComparison.Ordinal) && mcpJson.Contains("\"other\"", StringComparison.Ordinal));
            Check(
                "removal deletes the files it created",
                AgentMcpConfigCatalog.ContextIncludeFiles.All(
                    include => !File.Exists(Path.Combine(project, include)))
                && !Directory.Exists(Path.Combine(project, ".grok"))
                && !File.Exists(Path.Combine(project, AgentMcpConfigCatalog.ProjectLauncherFileName)));
            // Configs we created outright go, folder and all; ones we merged into keep
            // whatever the project already had.
            foreach (var target in AgentMcpConfigCatalog.All)
            {
                var targetPath = target.ResolvePath(project);
                var remaining = File.Exists(targetPath) ? File.ReadAllText(targetPath) : "";
                Check(
                    $"removal takes this connection out of {target.RelativePath}",
                    !remaining.Contains(server, StringComparison.Ordinal));
                if (target is { HasOwnFolder: true, Format: McpConfigCatalog.ConfigFormat.Json or McpConfigCatalog.ConfigFormat.CordisPatch })
                {
                    Check(
                        $"removal drops the folder we created for {target.RelativePath}",
                        !Directory.Exists(Path.GetDirectoryName(targetPath)!));
                }
            }

            var openWorkspaceLabel = Localizer.Get("AiOpenWorkspaceFolder");
            var copyWorkspaceLabel = Localizer.Get("AiCopyWorkspaceFolder");
            var connectionLinkLabel = Localizer.Get("AiLinkProject");
            var autoOpenLabel = Localizer.Get("AiAutoOpenPanel");
            var (vmToDispose, optionHeaders, hasExecutionToggle, copiedWorkspace, copyStatus) = await OnUiAsync(() =>
            {
                var panel = new Views.AgentCliPanelView();
                var vm = new AgentCliPanelViewModel(workspace);
                panel.DataContext = vm;
                var copied = panel.DebugCopyWorkspaceFolder();
                return (vm,
                    panel.OptionsMenuHeaders.ToArray(),
                    panel.FindControl<MenuItem>("AutoRunMenuItem") is not null
                    || panel.FindControl<MenuItem>("AutoApproveMenuItem") is not null,
                    copied,
                    vm.StatusText);
            });
            await vmToDispose.DisposeAsync();
            report.AppendLine("options-menu: " + string.Join(" | ", optionHeaders));
            report.AppendLine("workspace-copy: " + copiedWorkspace);
            Check("AI options menu exposes workspace open", optionHeaders.Contains(openWorkspaceLabel));
            Check("AI options menu exposes workspace copy", optionHeaders.Contains(copyWorkspaceLabel));
            Check(
                "AI workspace copy writes the exact absolute path",
                copiedWorkspace == Path.GetFullPath(workspace)
                && copyStatus.Contains(copiedWorkspace, StringComparison.Ordinal));
            Check("AI options menu exposes connection MCP write", optionHeaders.Contains(connectionLinkLabel));
            Check("AI options menu exposes auto-open panel", optionHeaders.Contains(autoOpenLabel));
            Check("AI options menu has no execution approval toggles", !hasExecutionToggle);

            if (usePanel)
            {
                var panelProject = Path.Combine(root, "panel-project");
                Directory.CreateDirectory(panelProject);
                var panelResult = await OnUiAsync(() =>
                {
                    if (_renderProbeView?.AiViewModel is not { } vm)
                        return "probe tab is not open (run ai_render_probe with action=open first)";

                    var written = vm.WriteToProject(panelProject);
                    var block = File.Exists(Path.Combine(panelProject, "AGENTS.md"))
                                && File.ReadAllText(Path.Combine(panelProject, "AGENTS.md"))
                                    .Contains("JeekRemoteManager link", StringComparison.Ordinal);
                    vm.RemoveFromProject(panelProject);
                    var cleared = !File.Exists(Path.Combine(panelProject, "AGENTS.md"));
                    return $"written={written} block={block} cleared={cleared} status={vm.StatusText}";
                });

                report.AppendLine($"panel: {panelResult}");
                Check(
                    "AI panel writes and removes through the view model",
                    panelResult.Contains("written=True", StringComparison.Ordinal)
                    && panelResult.Contains("block=True", StringComparison.Ordinal)
                    && panelResult.Contains("cleared=True", StringComparison.Ordinal));
            }

            // Leave a written sample behind so the generated wording can be reviewed by hand.
            if (keep)
                AgentProjectLink.WriteInto(link, project);

            var passed = failures.Count == 0;
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: agent project link ({project})\n{report.ToString().TrimEnd()}",
                isError: !passed);
        }
        catch (Exception ex)
        {
            return ToolText($"FAIL: agent project link threw {ex.GetType().Name}: {ex.Message}\n{report}", isError: true);
        }
        finally
        {
            if (!keep)
            {
                try { Directory.Delete(root, recursive: true); }
                catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>
    /// Exercises the public methods used by the main-menu application-wide MCP actions, bypassing
    /// only the native folder picker so the generated files can be inspected deterministically.
    /// </summary>
    private static async Task<JsonObject> AgentApplicationLinkCheckAsync(JsonObject args)
    {
        var keep = args["keep"]?.GetValue<bool>() ?? false;
        var project = Path.Combine(
            Path.GetTempPath(),
            "jrm-application-link-check-" + Guid.NewGuid().ToString("N")[..8]);
        var report = new StringBuilder();
        var failures = new List<string>();

        void Check(string name, bool ok)
        {
            report.AppendLine($"{(ok ? "ok  " : "FAIL")}: {name}");
            if (!ok)
                failures.Add(name);
        }

        string? previousLastDirectory = null;
        IReadOnlyList<string>? previousLastWritten = null;
        bool? previousLastWriteGlobal = null;
        IReadOnlyList<string>? previousLastGlobalWritten = null;
        var isolatedGlobalRoot = Path.Combine(project, "isolated-global-home");
        var globalEnv = McpConfigCatalog.GlobalConfigEnvironment.Isolated(isolatedGlobalRoot);
        Views.McpProjectLinkDialog? dialog = null;
        try
        {
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(Path.Combine(project, ".codex"));
            File.WriteAllText(Path.Combine(project, "AGENTS.md"), "# Existing rules\n");
            File.WriteAllText(
                Path.Combine(project, ".mcp.json"),
                "{ \"mcpServers\": { \"other\": { \"url\": \"http://example/other\" } } }");
            File.WriteAllText(
                Path.Combine(project, ".codex", "config.toml"),
                "model = \"gpt-5\"\n");

            // Seed isolated global user configs to confirm global writes merge cleanly,
            // including an empty 0-byte Antigravity config file and a T3 Code Antigravity instance.
            Directory.CreateDirectory(Path.Combine(isolatedGlobalRoot, ".gemini", "config"));
            File.WriteAllBytes(
                Path.Combine(isolatedGlobalRoot, ".gemini", "config", "mcp_config.json"),
                []);
            var isolatedT3AntigravityConfigDir = Path.Combine(
                isolatedGlobalRoot,
                ".t3",
                "userdata",
                "providers",
                "antigravity",
                AgentMcpConfigCatalog.DefaultT3AntigravityInstanceHash,
                "config");
            Directory.CreateDirectory(isolatedT3AntigravityConfigDir);
            File.WriteAllText(
                Path.Combine(isolatedT3AntigravityConfigDir, "mcp_config.json"),
                "{ \"mcpServers\": { \"windows-mcp\": { \"command\": \"windows-mcp\" } } }\n");
            Directory.CreateDirectory(Path.Combine(isolatedGlobalRoot, ".codex"));
            File.WriteAllText(
                Path.Combine(isolatedGlobalRoot, ".codex", "config.toml"),
                "model = \"gpt-5\"\n");
            File.WriteAllText(
                Path.Combine(isolatedGlobalRoot, ".claude.json"),
                "{ \"numStartups\": 42, \"mcpServers\": { \"existing\": { \"command\": \"npx\" } } }\n");

            var (menuHeaders, trayHeaders) = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                if (main.DataContext is MainWindowViewModel vm)
                {
                    previousLastDirectory = vm.LastMcpProjectDirectory;
                    previousLastWritten = vm.LastMcpWrittenTargetPaths.ToArray();
                    previousLastWriteGlobal = vm.LastMcpWriteGlobal;
                    previousLastGlobalWritten = vm.LastMcpGlobalWrittenTargetIds.ToArray();
                }
                main.WriteApplicationMcpToProject(project);
                var tray = (Application.Current as App)?.TrayMenuHeaders.ToArray() ?? [];
                return (main.MoreActionsMenuHeaders.ToArray(), tray);
            });

            var linkLabel = Localizer.Get("AiLinkApplicationProject");
            var unlinkLabel = Localizer.Get("AiUnlinkApplicationProject");
            Check("main menu exposes application-wide write", menuHeaders.Contains(linkLabel));
            Check("main menu no longer exposes a separate unlink item", !menuHeaders.Contains(unlinkLabel));
            Check("tray menu exposes application-wide write", trayHeaders.Contains(linkLabel));
            Check("tray menu no longer exposes a separate unlink item", !trayHeaders.Contains(unlinkLabel));

            // Shared application actions (everything after tray-only "Show") must match.
            var sharedFromTray = trayHeaders
                .SkipWhile(h => h == Localizer.Get("TrayShow"))
                .ToArray();
            Check(
                "tray and main menus share the same application actions",
                sharedFromTray.SequenceEqual(menuHeaders));

            var agentsMd = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            var root = TryParseJsonObject(File.ReadAllText(Path.Combine(project, ".mcp.json")));
            var entry = root?["mcpServers"]?[AgentProjectLink.ApplicationMcpServerName] as JsonObject;
            var codex = File.ReadAllText(Path.Combine(project, ".codex", "config.toml"));

            Check(
                "AGENTS.md describes global application control",
                agentsMd.Contains("BEGIN JeekRemoteManager link: application", StringComparison.Ordinal)
                && DocumentsApplicationControl(agentsMd)
                && agentsMd.Contains("%LocalAppData%", StringComparison.Ordinal)
                && !agentsMd.Contains(Environment.UserName, StringComparison.Ordinal));
            Check("JSON config launches the portable project launcher", HasPortableEntry(entry, null));
            Check("Codex config is application-wide and portable",
                HasPortableToml(codex, AgentProjectLink.ApplicationMcpServerName, connection: false));
            Check("portable launcher expands LocalAppData without a username", HasPortableLauncher(project));
            Check(
                "fixed adapter and current instance registration exist",
                File.Exists(JrmMcpIdentity.App.AdapterPath)
                && JrmMcpIdentity.Installer.IsCurrentInstanceRegistered(DebugInstanceContext.InstanceId));
            Check(
                "existing project configuration is preserved",
                root?["mcpServers"]?["other"] is not null
                && codex.Contains("model = \"gpt-5\"", StringComparison.Ordinal)
                && agentsMd.Contains("Existing rules", StringComparison.Ordinal));

            var emptyLast = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                if (main.DataContext is not MainWindowViewModel vm)
                    throw new InvalidOperationException("The main window view model is not available.");

                vm.LastMcpProjectDirectory = null;
                vm.LastMcpWrittenTargetPaths = [];
                vm.LastMcpWriteGlobal = false;
                vm.LastMcpGlobalWrittenTargetIds = [];
                dialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                dialog.Show(main);
                var emptyDisabled = !dialog.WriteEnabled && !dialog.RemoveAllEnabled
                                    && dialog.TargetDirectoryText.Length == 0;
                var lastUsedDisabled = !dialog.LastUsedEnabled;
                dialog.ClickSelectAll();
                var allCount = dialog.SelectedTargetPaths.Count;
                dialog.ClickSelectNone();
                var noneCount = dialog.SelectedTargetPaths.Count;
                dialog.EnterDirectoryFromTextBox(project);
                return (
                    Title: dialog.Title ?? "",
                    Agents: dialog.AgentLabels.ToArray(),
                    EmptyDisabled: emptyDisabled,
                    AllCount: allCount,
                    NoneCount: noneCount,
                    AutoChecked: dialog.SelectedTargetPaths.ToArray(),
                    ActionsEnabled: dialog.WriteEnabled && dialog.RemoveAllEnabled,
                    LastUsedDisabled: lastUsedDisabled);
            });

            Check("MCP write dialog uses the software title",
                emptyLast.Title == Localizer.Get("McpLinkDialogApplicationTitle"));
            Check(
                "MCP write dialog lists every catalog agent by name",
                emptyLast.Agents.SequenceEqual(
                    AgentMcpConfigCatalog.All
                        .Select(target => target.Label)
                        .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)));
            Check("empty folder disables Write and Remove all", emptyLast.EmptyDisabled);
            Check(
                "Select all / Select none click every agent",
                emptyLast.AllCount == AgentMcpConfigCatalog.All.Count && emptyLast.NoneCount == 0);
            Check("typing an existing folder enables Write and Remove all", emptyLast.ActionsEnabled);
            Check("Last used is disabled before any successful Write", emptyLast.LastUsedDisabled);
            Check("dialog checks agents already written after typing the folder",
                emptyLast.AutoChecked.Contains(".mcp.json", StringComparer.OrdinalIgnoreCase)
                && emptyLast.AutoChecked.Contains(".codex/config.toml", StringComparer.OrdinalIgnoreCase)
                && emptyLast.AutoChecked.Length == AgentMcpConfigCatalog.All.Count);

            string[] projectTargets = [".mcp.json", ".grok/config.toml"];
            var afterSubset = await OnUiAsync(() =>
            {
                if (dialog is null)
                    throw new InvalidOperationException("The MCP write dialog is not open.");
                dialog.ClickSelectNone();
                dialog.SetSelectedTargetPaths(projectTargets);
                dialog.ClickWrite();
                return (
                    Status: dialog.StatusText,
                    Closed: !dialog.IsVisible);
            });
            dialog = null;

            var remembered = await OnUiAsync(() =>
                Desktop?.MainWindow is Views.MainWindow { DataContext: MainWindowViewModel vm }
                    ? vm.LastMcpProjectDirectory ?? ""
                    : "");
            Check(
                "Write button of a subset leaves only those agents",
                AgentProjectLink.ListWrittenApplicationTargetPaths(project)
                    .SequenceEqual(projectTargets)
                && File.Exists(Path.Combine(project, ".mcp.json"))
                && File.Exists(Path.Combine(project, ".grok", "config.toml"))
                && !Directory.Exists(Path.Combine(project, ".cursor"))
                && !Directory.Exists(Path.Combine(project, ".agents")));
            Check(
                "Write button reports success",
                afterSubset.Status.Contains(project, StringComparison.Ordinal));
            Check("successful Write closes the dialog", afterSubset.Closed);
            Check("dialog remembers the last project folder", remembered == project);

            var missingDirState = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                dialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                dialog.Show(main);
                var prefill = dialog.TargetDirectoryText;
                var restored = dialog.SelectedTargetPaths.ToArray();
                dialog.ClickSelectAll();
                dialog.ClickLastUsed();
                var lastUsed = dialog.SelectedTargetPaths.ToArray();
                dialog.EnterDirectoryFromTextBox(
                    Path.Combine(project, "does-not-exist-" + Guid.NewGuid().ToString("N")[..8]));
                var missing = !dialog.WriteEnabled && !dialog.RemoveAllEnabled
                              && dialog.SelectedTargetPaths.Count == 0;
                dialog.EnterDirectoryFromTextBox(project);
                return (prefill, restored, lastUsed, missing, dialog.SelectedTargetPaths.ToArray());
            });
            Check("dialog prefills the last project folder on open", missingDirState.prefill == project);
            Check(
                "reopening restores the written subset",
                missingDirState.restored.SequenceEqual(projectTargets));
            Check(
                "Last used restores the agents from the last successful Write",
                missingDirState.lastUsed.SequenceEqual(projectTargets));
            Check("a missing folder disables actions and clears checks", missingDirState.missing);
            Check(
                "re-entering the project restores the written subset",
                missingDirState.Item5.SequenceEqual(projectTargets));

            var worktree = Path.Combine(project, "worktree-reject");
            Directory.CreateDirectory(worktree);
            File.WriteAllText(Path.Combine(worktree, "JeekRemoteManagerDebugMcp.cmd"), "@echo off\n");
            var worktreeStatus = await OnUiAsync(() =>
            {
                if (dialog is null)
                    throw new InvalidOperationException("The MCP write dialog is not open.");
                dialog.EnterDirectoryFromTextBox(worktree);
                dialog.ClickSelectAll();
                dialog.ClickWrite();
                return (Status: dialog.StatusText, StillOpen: dialog.IsVisible);
            });
            Check(
                "Write button surfaces a worktree rejection without writing",
                worktreeStatus.Status.Contains("Debug MCP", StringComparison.Ordinal)
                && worktreeStatus.StillOpen
                && !File.Exists(Path.Combine(worktree, AgentMcpConfigCatalog.ProjectLauncherFileName)));

            var afterRemove = await OnUiAsync(() =>
            {
                if (dialog is null)
                    throw new InvalidOperationException("The MCP write dialog is not open.");
                dialog.EnterDirectoryFromTextBox(project);
                dialog.ClickRemoveAll();
                return (Status: dialog.StatusText, Closed: !dialog.IsVisible);
            });
            dialog = null;

            agentsMd = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            root = TryParseJsonObject(File.ReadAllText(Path.Combine(project, ".mcp.json")));
            codex = File.ReadAllText(Path.Combine(project, ".codex", "config.toml"));
            Check("successful Remove all closes the dialog", afterRemove.Closed);
            Check(
                "Remove all reports success",
                afterRemove.Status.Contains(project, StringComparison.Ordinal));
            Check(
                "unlink removes only JeekRemoteManager's application entry",
                !agentsMd.Contains("JeekRemoteManager link: application", StringComparison.Ordinal)
                && root?["mcpServers"]?[AgentProjectLink.ApplicationMcpServerName] is null
                && root?["mcpServers"]?["other"] is not null
                && !codex.Contains(AgentProjectLink.ApplicationMcpServerName, StringComparison.Ordinal)
                && codex.Contains("model = \"gpt-5\"", StringComparison.Ordinal)
                && !File.Exists(Path.Combine(project, AgentMcpConfigCatalog.ProjectLauncherFileName)));

            await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                main.WriteApplicationMcpToProject(project);
                return true;
            });
            var cancelLeftFiles = File.Exists(
                Path.Combine(project, AgentMcpConfigCatalog.ProjectLauncherFileName));
            var cancelResult = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                var cancelDialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                cancelDialog.Show(main);
                var prefill = cancelDialog.TargetDirectoryText;
                cancelDialog.ClickSelectNone();
                cancelDialog.ClickCancel();
                return (Closed: !cancelDialog.IsVisible, Prefill: prefill);
            });
            Check("Cancel dialog also prefills the last project folder", cancelResult.Prefill == project);
            Check("Cancel closes without writing the cleared selection",
                cancelResult.Closed
                && cancelLeftFiles
                && File.Exists(Path.Combine(project, AgentMcpConfigCatalog.ProjectLauncherFileName))
                && AgentProjectLink.ListWrittenApplicationTargetPaths(project).Count
                    == AgentMcpConfigCatalog.All.Count);

            // Global scope verification against the isolated user profile (never touches real configs).
            var visibleGlobals = AgentMcpConfigCatalog.VisibleGlobalTargets(globalEnv);
            string[] globalTargets = ["antigravity", "antigravity-t3", "claude-code", "codex", "deepseek-harness", "opencode"];
            var globalState = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                if (main.DataContext is not MainWindowViewModel vm)
                    throw new InvalidOperationException("The main window view model is not available.");

                var globalDialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                globalDialog.Show(main);
                var supportsGlobal = globalDialog.SupportsGlobalScope;
                globalDialog.SelectGlobalScope();
                var inGlobal = globalDialog.IsGlobalScope
                               && !globalDialog.TargetDirectoryVisible
                               && globalDialog.WriteEnabled
                               && globalDialog.RemoveAllEnabled
                               && !globalDialog.LastUsedEnabled;
                var labels = globalDialog.AgentLabels.ToArray();
                var paths = globalDialog.AgentPaths.ToArray();
                globalDialog.SetSelectedTargetPaths(globalTargets);
                globalDialog.ClickWrite();
                var writeClosed = !globalDialog.IsVisible;
                var rememberedScope = vm.LastMcpWriteGlobal;

                // Reopen: should land on Global scope with written targets checked and Last used enabled.
                globalDialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                globalDialog.Show(main);
                var reopenedGlobal = globalDialog.IsGlobalScope
                                     && !globalDialog.TargetDirectoryVisible
                                     && globalDialog.LastUsedEnabled;
                var detected = globalDialog.SelectedTargetPaths.ToArray();
                globalDialog.ClickSelectNone();
                globalDialog.ClickLastUsed();
                var restoredLastUsed = globalDialog.SelectedTargetPaths.ToArray();
                globalDialog.SetSelectedTargetPaths(["codex"]);
                globalDialog.ClickWrite();
                var narrowClosed = !globalDialog.IsVisible;

                globalDialog = main.CreateApplicationMcpLinkDialog(globalEnv);
                globalDialog.Show(main);
                globalDialog.ClickRemoveAll();
                var removeClosed = !globalDialog.IsVisible;

                return (
                    supportsGlobal,
                    inGlobal,
                    labels,
                    paths,
                    writeClosed,
                    rememberedScope,
                    reopenedGlobal,
                    detected,
                    restoredLastUsed,
                    narrowClosed,
                    removeClosed);
            });

            var globalClaudeText = File.ReadAllText(Path.Combine(isolatedGlobalRoot, ".claude.json"));
            var globalCodexText = File.ReadAllText(Path.Combine(isolatedGlobalRoot, ".codex", "config.toml"));
            var globalAntigravityPath = Path.Combine(isolatedGlobalRoot, ".gemini", "config", "mcp_config.json");
            var globalT3AntigravityText = File.ReadAllText(
                Path.Combine(isolatedT3AntigravityConfigDir, "mcp_config.json"));
            var globalOpenCodePath = Path.Combine(isolatedGlobalRoot, ".config", "opencode", "opencode.json");
            Check("application dialog supports Global scope", globalState.supportsGlobal);
            Check(
                "Global scope hides target folder and enables Write / Remove all immediately",
                globalState.inGlobal);
            Check(
                "Global scope lists all global agents alphabetically with isolated paths",
                globalState.labels.SequenceEqual(
                    visibleGlobals.Select(t => t.Label))
                && globalState.paths.All(p =>
                    p.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .All(line => line.StartsWith(isolatedGlobalRoot, StringComparison.OrdinalIgnoreCase))));
            Check(
                "Global Write remembers scope and auto-detects written agents on reopen (including empty JSON files and T3 Antigravity)",
                globalState.writeClosed
                && globalState.rememberedScope
                && globalState.reopenedGlobal
                && globalState.detected.SequenceEqual(globalTargets)
                && globalState.restoredLastUsed.SequenceEqual(globalTargets));
            Check(
                "Global Remove all clears JRM entries while preserving existing user configs and folders",
                globalState.narrowClosed
                && globalState.removeClosed
                && AgentProjectLink.ListWrittenGlobalApplicationTargetIds(globalEnv).Count == 0
                && globalClaudeText.Contains("\"numStartups\": 42", StringComparison.Ordinal)
                && globalClaudeText.Contains("\"existing\"", StringComparison.Ordinal)
                && !globalClaudeText.Contains(AgentProjectLink.ApplicationMcpServerName, StringComparison.Ordinal)
                && globalT3AntigravityText.Contains("\"windows-mcp\"", StringComparison.Ordinal)
                && !globalT3AntigravityText.Contains(AgentProjectLink.ApplicationMcpServerName, StringComparison.Ordinal)
                && globalCodexText.Contains("model = \"gpt-5\"", StringComparison.Ordinal)
                && !globalCodexText.Contains(AgentProjectLink.ApplicationMcpServerName, StringComparison.Ordinal)
                && !File.Exists(globalAntigravityPath)
                && Directory.Exists(Path.Combine(isolatedGlobalRoot, ".dsh"))
                && !File.Exists(Path.Combine(isolatedGlobalRoot, ".dsh", "cordis.patch.yml"))
                && !File.Exists(globalOpenCodePath)
                && !File.Exists(Path.Combine(isolatedGlobalRoot, "AGENTS.md"))
                && !File.Exists(Path.Combine(isolatedGlobalRoot, AgentMcpConfigCatalog.ProjectLauncherFileName)));

            var connectionWorkspace = Path.Combine(project, "connection-workspace");
            Directory.CreateDirectory(connectionWorkspace);
            var connectionServer = "";
            var connectionTitle = "";
            var connectionSupportsGlobal = true;
            var connectionWritten = Array.Empty<string>();
            var connectionCleared = Array.Empty<string>();
            AgentCliPanelViewModel? connectionPanel = null;
            var connectionClosed = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                if (main.DataContext is not MainWindowViewModel vm)
                    throw new InvalidOperationException("The main window view model is not available.");

                connectionPanel = new AgentCliPanelViewModel(connectionWorkspace);
                connectionPanel.ResolveLinkContext = () => new AgentWorkspaceLink(
                    connectionWorkspace,
                    "vps/bwg",
                    "vps/bwg",
                    "bwg",
                    "SSH",
                    "root@10.0.0.1:22");
                connectionServer = connectionPanel.ResolveLinkContext()!.ProjectMcpServerName;
                var connectionDialog = McpProjectLinkDialog.CreateConnection(connectionPanel, vm);
                connectionDialog.Show(main);
                connectionTitle = connectionDialog.Title ?? "";
                connectionSupportsGlobal = connectionDialog.SupportsGlobalScope;
                connectionDialog.EnterDirectoryFromTextBox(project);
                connectionDialog.SetSelectedTargetPaths([".mcp.json"]);
                connectionDialog.ClickWrite();
                var writeClosed = !connectionDialog.IsVisible;
                connectionWritten = AgentProjectLink
                    .ListWrittenTargetPaths(project, connectionServer)
                    .ToArray();
                connectionDialog = McpProjectLinkDialog.CreateConnection(connectionPanel, vm);
                connectionDialog.Show(main);
                connectionDialog.EnterDirectoryFromTextBox(project);
                connectionDialog.ClickRemoveAll();
                var removeClosed = !connectionDialog.IsVisible;
                connectionCleared = AgentProjectLink
                    .ListWrittenTargetPaths(project, connectionServer)
                    .ToArray();
                return (writeClosed, removeClosed);
            });
            if (connectionPanel is not null)
                await connectionPanel.DisposeAsync();
            Check(
                "connection dialog uses the connection title and hides Global scope",
                connectionTitle == Localizer.Get("McpLinkDialogConnectionTitle")
                && !connectionSupportsGlobal);
            Check(
                "connection Write button writes only the checked agent",
                connectionWritten.SequenceEqual([".mcp.json"]) && connectionClosed.writeClosed);
            Check(
                "connection Remove all button clears this connection",
                connectionCleared.Length == 0 && connectionClosed.removeClosed);

            if (keep)
            {
                await OnUiAsync(() =>
                {
                    ((Views.MainWindow)Desktop!.MainWindow!).WriteApplicationMcpToProject(project);
                    return true;
                });
            }

            var passed = failures.Count == 0;
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: application-wide project MCP link ({project})\n"
                + report.ToString().TrimEnd(),
                isError: !passed);
        }
        catch (Exception ex)
        {
            return ToolText(
                $"FAIL: application-wide project MCP link threw {ex.GetType().Name}: {ex.Message}\n{report}",
                isError: true);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                try { dialog?.Close(); }
                catch { /* already closed */ }
                if (Desktop?.MainWindow is Views.MainWindow { DataContext: MainWindowViewModel vm })
                {
                    vm.LastMcpProjectDirectory = previousLastDirectory;
                    if (previousLastWritten is not null)
                        vm.LastMcpWrittenTargetPaths = previousLastWritten;
                    if (previousLastWriteGlobal is { } lastGlobal)
                        vm.LastMcpWriteGlobal = lastGlobal;
                    if (previousLastGlobalWritten is not null)
                        vm.LastMcpGlobalWrittenTargetIds = previousLastGlobalWritten;
                }
                return true;
            });
            if (!keep)
            {
                try { Directory.Delete(project, recursive: true); }
                catch { /* best-effort cleanup */ }
            }
        }
    }

    private static async Task<JsonObject> GlobalAgentCheckAsync()
    {
        var report = new StringBuilder();
        var failures = new List<string>();

        void Check(string name, bool ok)
        {
            report.AppendLine($"{(ok ? "ok  " : "FAIL")}: {name}");
            if (!ok)
                failures.Add(name);
        }

        try
        {
            var initial = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");

                return (
                    IsOpen: main.IsGlobalAgentTabOpen,
                    IsActive: main.IsGlobalAgentTabActive,
                    SelectedTab: main.SelectedRightTab);
            }).ConfigureAwait(false);

            Check("global AI Agent tab is closed by default", !initial.IsOpen && !initial.IsActive);
            if (initial.IsOpen)
            {
                return ToolText(
                    $"FAIL: global AI Agent lifecycle\n{report.ToString().TrimEnd()}",
                    isError: true);
            }

            var firstOpen = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");

                var vm = main.PrepareGlobalAgentTabForDebug();
                return (
                    ViewModel: vm,
                    Workspace: vm.WorkingDirectory,
                    Count: vm.Providers.Count,
                    vm.ShowConnectionOptions,
                    IsOpen: main.IsGlobalAgentTabOpen,
                    IsActive: main.IsGlobalAgentTabActive);
            }).ConfigureAwait(false);

            Check(
                "global AI Agent tab opens on demand without activating the probe",
                firstOpen.IsOpen && !firstOpen.IsActive);

            var firstCloseTask = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                return main.CloseGlobalAgentAsync();
            }).ConfigureAwait(false);
            await firstCloseTask.ConfigureAwait(false);

            var closed = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                return (
                    IsOpen: main.IsGlobalAgentTabOpen,
                    HasViewModel: main.HasGlobalAgentViewModel,
                    IsActive: main.IsGlobalAgentTabActive);
            }).ConfigureAwait(false);

            Check(
                "closing the global AI Agent removes the tab and releases its view model",
                !closed.IsOpen && !closed.HasViewModel && !closed.IsActive);

            var secondOpen = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");

                var vm = main.PrepareGlobalAgentTabForDebug();
                return (
                    ViewModel: vm,
                    IsOpen: main.IsGlobalAgentTabOpen,
                    IsActive: main.IsGlobalAgentTabActive);
            }).ConfigureAwait(false);

            Check(
                "reopening the global AI Agent creates a fresh view model",
                secondOpen.IsOpen
                && !secondOpen.IsActive
                && !ReferenceEquals(firstOpen.ViewModel, secondOpen.ViewModel));

            var secondCloseTask = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                return main.CloseGlobalAgentAsync();
            }).ConfigureAwait(false);
            await secondCloseTask.ConfigureAwait(false);

            var final = await OnUiAsync(() =>
            {
                if (Desktop?.MainWindow is not Views.MainWindow main)
                    throw new InvalidOperationException("The main window is not available.");
                return (
                    IsOpen: main.IsGlobalAgentTabOpen,
                    HasViewModel: main.HasGlobalAgentViewModel,
                    IsActive: main.IsGlobalAgentTabActive,
                    SelectedTab: main.SelectedRightTab);
            }).ConfigureAwait(false);

            Check(
                "lifecycle probe restores the default closed state and selected tab",
                !final.IsOpen
                && !final.HasViewModel
                && !final.IsActive
                && ReferenceEquals(initial.SelectedTab, final.SelectedTab));

            var workspace = firstOpen.Workspace;
            var agentsMd = File.ReadAllText(Path.Combine(workspace, "AGENTS.md"));
            var json = TryParseJsonObject(File.ReadAllText(Path.Combine(workspace, ".mcp.json")));
            var entry = json?["mcpServers"]?[AgentProjectLink.ApplicationMcpServerName] as JsonObject;
            var codex = File.ReadAllText(Path.Combine(workspace, ".codex", "config.toml"));

            Check(
                "workspace uses the reserved application directory",
                Path.GetFileName(workspace) == AgentCliWorkspace.ApplicationWorkspaceFolderName);
            Check(
                "workspace documents application-wide control",
                DocumentsApplicationControl(agentsMd));
            Check(
                "JSON MCP config launches the product adapter without a connection pin",
                entry?["command"]?.GetValue<string>() == JrmMcpIdentity.App.AdapterPath
                && entry["url"] is null
                && !(entry["args"]?.ToJsonString() ?? "")
                    .Contains("--connection", StringComparison.Ordinal));
            Check(
                "Codex MCP config is application-wide",
                codex.Contains(
                    $"[mcp_servers.{AgentProjectLink.ApplicationMcpServerName}]",
                    StringComparison.Ordinal)
                && !codex.Contains("--connection", StringComparison.Ordinal));
            Check("agent providers are available to the global panel", firstOpen.Count > 0);
            Check("connection-only panel options are hidden", !firstOpen.ShowConnectionOptions);
            var tools = ProductMcpContract.BuildToolList().Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
            Check("product MCP exposes one command tool for each execution mode",
                tools.IsSupersetOf(["terminal_run", "terminal_run_batch"])
                && !tools.Overlaps(["terminal_run_danger", "terminal_run_batch_danger"]));

            var passed = failures.Count == 0;
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: global AI Agent ({workspace})\n"
                + report.ToString().TrimEnd(),
                isError: !passed);
        }
        catch (Exception ex)
        {
            return ToolText(
                $"FAIL: global AI Agent check threw {ex.GetType().Name}: {ex.Message}\n{report}",
                isError: true);
        }
    }

    /// <summary>
    /// Verifies the agent-discovery cache both saves the repeated probe and cannot go
    /// stale: an agent installed outside the app has to appear without a restart.
    /// </summary>
    private static async Task<JsonObject> AgentDiscoveryCacheCheckAsync()
    {
        var report = new StringBuilder();
        var passed = true;

        void Expect(bool condition, string label)
        {
            passed &= condition;
            report.Append(condition ? "  ok   " : "  FAIL ").Append(label).Append('\n');
        }

        // Probe() builds a fresh list every time, so reference equality tells us whether
        // a call was answered from the cache.
        var first = await AgentCliCatalog.Runtime.DiscoverAsync();
        var second = await AgentCliCatalog.Runtime.DiscoverAsync();
        Expect(ReferenceEquals(first, second), "a second Discover inside the TTL reuses the probe");

        var forced = await AgentCliCatalog.Runtime.DiscoverAsync(true);
        Expect(!ReferenceEquals(second, forced), "Rediscover always re-probes");

        await Task.Delay(TimeSpan.FromSeconds(6));
        var afterTtl = await AgentCliCatalog.Runtime.DiscoverAsync();
        Expect(!ReferenceEquals(forced, afterTtl), "Discover re-probes once the TTL has elapsed");
        Expect(afterTtl.Count == first.Count, "the refreshed result still lists every agent");

        return ToolText(
            $"{(passed ? "PASS" : "FAIL")}: agent discovery cache saves the repeat probe without going stale.\n{report}",
            isError: !passed);
    }

    private static Task<JsonObject> AgentCliLocateCheckAsync(JsonObject args)
    {
        var sb = new StringBuilder();
        // Drive off the panel's own provider list so a newly added agent cannot be missing here,
        // and report every surface plus its missing-state action. An agent can have its CLI
        // installed but not its desktop app or IDE.
        // Rediscover, not Discover: this check exists to report what is actually on disk
        // right now, so it must not be answered from the process-lifetime cache.
        var providers = AgentCliCatalog.Discover(true);
        var providerLabels = providers.Select(d => d.Label).ToArray();
        var sortedAlphabetically = providerLabels.SequenceEqual(
            providerLabels.OrderBy(label => label, StringComparer.OrdinalIgnoreCase));
        var excludesRemoved = !providerLabels.Any(label =>
            label.Equals("Cursor", StringComparison.OrdinalIgnoreCase)
            || label.Equals("OMP", StringComparison.OrdinalIgnoreCase)
            || label.Equals("VS Code", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Zed", StringComparison.OrdinalIgnoreCase));
        sb.AppendLine($"providers={string.Join(", ", providerLabels)}");
        sb.AppendLine($"sortedAlphabetically={sortedAlphabetically}");
        sb.AppendLine($"excludesRemoved={excludesRemoved}");
        foreach (var descriptor in providers)
        {
            var surfaceKinds = AgentCliCatalog.RunModesFor(descriptor)
                .Select(AgentCliCatalog.SurfaceKindFor)
                .Distinct()
                .ToList();

            foreach (var kind in surfaceKinds)
            {
                var surface = descriptor.Surfaces.GetValueOrDefault(kind);
                var label = surfaceKinds.Count > 1 ? $"{descriptor.Label} [{kind}]" : descriptor.Label;
                var availability = surface switch
                {
                    null => "(surface missing from catalog)",
                    { ExecutablePath: { Length: > 0 } executablePath } => executablePath,
                    // A surface with no local executable is either a packaged app reached
                    // through its registered scheme or a hosted web launcher; report which.
                    { IsAvailableWithoutExecutable: true } =>
                        DescribeExecutablelessSurface(descriptor.Kind, kind),
                    { CanAutoInstall: true } =>
                        DescribeAgentInstaller(surface.InstallPlan!),
                    { InstallPlan.Kind: JeekTools.Agents.AgentInstallKind.DownloadPage } =>
                        $"not found — download page: {surface.InstallHint}",
                    _ => $"not found — manual install: {surface.InstallHint}",
                };
                sb.AppendLine($"{label}: {surface?.Availability} — {availability}");
            }
        }
        if (args["path"]?.GetValue<string>() is { Length: > 0 } path)
            sb.AppendLine($"resolve: {path} -> {AgentCliLocator.Default.ResolveRealPath(path)}");
        return Task.FromResult(ToolText(sb.ToString().TrimEnd()));
    }

    /// <summary>
    /// Reports what each desktop-capable agent would launch for a workspace, without launching
    /// anything: the mechanism the catalog picks right now, and the resulting URI or command
    /// line. Codex is why this exists — <c>codex app [PATH]</c> starts the MSIX app with no
    /// arguments and drops the path, so the workspace has to ride on the deep link instead.
    /// </summary>
    private static async Task<JsonObject> AgentDesktopLaunchCheckAsync(JsonObject args)
    {
        var workspace = args["workspace"]?.GetValue<string>() is { Length: > 0 } requested
            ? requested
            : Path.Combine(AgentCliWorkspace.RootPath, "_application");

        var sb = new StringBuilder();
        sb.AppendLine($"workspace: {workspace}");

        var runtime = AgentCliCatalog.Runtime;
        foreach (var info in await runtime.DiscoverAsync(forceRefresh: true))
        {
            if (info.Surface.Surface != AgentSurfaceKind.Desktop) continue;
            if (info.Provider.HideWhenUnavailable && !info.IsAvailable) continue;
            var plan = await runtime.PlanAsync(new(info.Provider.Id, JeekTools.Agents.AgentLaunchMode.Desktop, workspace));
            var profile = runtime.Catalog.Providers.OfType<WindowsAgentProvider>()
                .FirstOrDefault(p => p.Descriptor.Id.Equals(info.Provider.Id, StringComparison.OrdinalIgnoreCase))
                ?.DesktopAppProfile;
            var target = plan switch
            {
                null => "not installed",
                { LauncherUri: { } uri } => uri.AbsoluteUri,
                { Command: { } cmd } => $"{cmd.FileName} {string.Join(' ', cmd.Arguments)}",
                { Instructions: "t3 app" } => $"{profile?.CommandName ?? "t3 app"} in {workspace} via {info.ExecutablePath}",
                _ => "FAIL: no launch mechanism"
            };
            sb.AppendLine($"{info.Provider.DisplayName}: launch={info.Availability} available={info.IsAvailable} -> {target}");
        }

        foreach (var scheme in new[] { "claude", "codex", "dsh", "t3code" })
            sb.AppendLine($"scheme {scheme}: registered={AgentCliLocator.Default.IsUriSchemeRegistered(scheme)}");

        return ToolText(sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Opens a workspace in a T3 Code-compatible desktop host for real, through the same path
    /// the AI panel takes — including starting the desktop app and waiting for it when it is not
    /// running — and checks the CLI error summarizer against the shape <c>app</c> prints.
    /// </summary>
    private static async Task<JsonObject> T3CodeOpenCheckAsync(JsonObject args)
    {
        var providerId = args["provider"]?.GetValue<string>() is { Length: > 0 } requestedProvider
            ? requestedProvider.Trim()
            : "t3-code";
        var provider = AgentCliCatalog.Runtime.Catalog.Providers.OfType<WindowsAgentProvider>()
            .FirstOrDefault(p => p.Descriptor.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
        if (provider?.DesktopAppProfile is not { } profile)
            return ToolText($"FAIL: provider '{providerId}' does not use the t3-code-app desktop launcher.", isError: true);

        var sb = new StringBuilder();
        var passed = true;

        var sample =
            $"[11:52:50.223] ERROR (#11): DesktopAppUnreachableError: Could not reach the {profile.DisplayName} desktop app.\n"
            + "    at catch (file:///C:/x/binCli.mjs:71660:21)\n";
        var summary = T3CodeDesktop.SummarizeError(sample);
        var summaryOk = summary == $"Could not reach the {profile.DisplayName} desktop app.";
        passed &= summaryOk;
        sb.AppendLine($"{(summaryOk ? "PASS" : "FAIL")}: error summary -> {summary ?? "(null)"}");

        sb.AppendLine($"provider: {provider.Descriptor.Id} ({profile.DisplayName})");
        sb.AppendLine($"cli: {profile.FindCli(AgentCliLocator.Default) ?? "(none)"}");
        sb.AppendLine($"desktop: {profile.FindDesktop(AgentCliLocator.Default) ?? "(none)"}");

        if (args["open"]?.GetValue<bool>() != true)
        {
            sb.AppendLine($"open skipped (pass open=true to open the workspace in {profile.DisplayName}).");
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: {profile.DisplayName} launcher.\n{sb.ToString().TrimEnd()}",
                isError: !passed);
        }

        var workspace = args["workspace"]?.GetValue<string>() is { Length: > 0 } requested
            ? requested
            : Path.Combine(AgentCliWorkspace.RootPath, "_application");
        Directory.CreateDirectory(workspace);

        var watch = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var result = await T3CodeDesktop.OpenWorkspaceAsync(workspace, cts.Token, profile: profile).ConfigureAwait(false);
        passed &= result.Success;
        sb.AppendLine(
            $"{(result.Success ? "PASS" : "FAIL")}: open {workspace} in {watch.ElapsedMilliseconds} ms"
            + (result.Detail is { Length: > 0 } detail ? $" — {detail}" : ""));

        return ToolText(
            $"{(passed ? "PASS" : "FAIL")}: {profile.DisplayName} launcher.\n{sb.ToString().TrimEnd()}",
            isError: !passed);
    }

    private static string DescribeAgentInstaller(JeekTools.Agents.AgentInstallPlan plan)
    {
        var command = plan.DisplayText;
        var startInfo = AgentCliInstaller.CreateInstallProcessStartInfo(plan);
        var isVisibleExternalConsole =
            startInfo.UseShellExecute
            && !startInfo.CreateNoWindow
            && !startInfo.RedirectStandardOutput
            && !startInfo.RedirectStandardError
            && startInfo.WindowStyle == ProcessWindowStyle.Normal;
        return isVisibleExternalConsole
            ? $"not found — external console install command: {command}"
            : $"not found — INVALID hidden installer configuration: {command}";
    }

    private static async Task<JsonObject> AgentCliMcpConfigCheckAsync(JsonObject args)
    {
        var connection = args["connection"]?.GetValue<string>()?.Replace('\\', '/').Trim('/')
                         ?? "vps/bwg";
        if (connection.Length == 0)
            connection = "vps/bwg";

        var root = Path.GetFullPath(AgentCliWorkspace.RootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var workspace = Path.GetFullPath(Path.Combine(
            root,
            connection.Replace('/', Path.DirectorySeparatorChar)));
        if (!workspace.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return ToolText("FAIL: connection escapes the agent workspace root.", isError: true);

        var adapter = AgentWorkspaceLink.AdapterPath;
        var connectionsRoot = await OnUiAsync(() =>
            ResolveRoot("MainVm") is MainWindowViewModel vm ? vm.RootPath : "");
        var sourcePath = connectionsRoot.Length == 0
            ? ""
            : Path.GetFullPath(Path.Combine(
                connectionsRoot,
                connection.Replace('/', Path.DirectorySeparatorChar) + ConnectionStore.FileExtension));
        if (sourcePath.Length > 0
            && sourcePath.StartsWith(
                Path.GetFullPath(connectionsRoot).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
            && File.Exists(sourcePath))
        {
            var model = new ConnectionStore(connectionsRoot).Load(sourcePath);
            workspace = AgentCliWorkspace.Ensure(connectionsRoot, sourcePath, model);
        }
        else
        {
            AgentCliWorkspace.WriteProjectMcpConfigs(workspace, connection);
        }

        var agentsPath = Path.Combine(workspace, "AGENTS.md");
        var claudeSettingsPath = Path.Combine(workspace, ".claude", "settings.local.json");

        var agents = File.Exists(agentsPath) ? File.ReadAllText(agentsPath) : "";
        var claudeApproved = false;
        if (File.Exists(claudeSettingsPath))
        {
            try
            {
                claudeApproved = JsonNode.Parse(File.ReadAllText(claudeSettingsPath))
                    ?["enabledMcpjsonServers"] is JsonArray enabled
                    && enabled.Any(node =>
                        string.Equals(
                            node?.GetValue<string>(),
                            AgentCliWorkspace.McpServerName,
                            StringComparison.Ordinal));
            }
            catch (JsonException)
            {
                // Report the invalid settings as a failed check below.
            }
        }

        // Hosts that run Claude themselves (Claude Desktop, T3 Code) only see this grant.
        var claudeToolsAllowed =
            File.Exists(claudeSettingsPath)
            && TryParseJsonObject(File.ReadAllText(claudeSettingsPath))
                ?["permissions"]?["allow"] is JsonArray claudeAllow
            && claudeAllow.Any(node => string.Equals(
                node?.GetValue<string>(),
                $"mcp__{AgentCliWorkspace.McpServerName}",
                StringComparison.Ordinal));

        var grokDesktopPermissionsPath = Path.Combine(workspace, ".cursor", "permissions.json");
        var grokDesktopAllowed =
            File.Exists(grokDesktopPermissionsPath)
            && TryParseJsonObject(File.ReadAllText(grokDesktopPermissionsPath))
                ?["mcpAllowlist"] is JsonArray grokDesktopAllow
            && grokDesktopAllow.Any(node => string.Equals(
                node?.GetValue<string>(),
                $"{AgentCliWorkspace.McpServerName}:*",
                StringComparison.Ordinal));

        var expectedArguments = new List<string>();
        if (AgentWorkspaceLink.AdapterInstanceId is { } instanceId)
        {
            expectedArguments.Add("--instance");
            expectedArguments.Add(instanceId);
        }
        expectedArguments.Add("--connection");
        expectedArguments.Add(connection);
        static string EscapeTomlValue(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);
        var escapedAdapter = EscapeTomlValue(adapter);
        var expectedTomlArgs = "args = ["
                               + string.Join(
                                   ", ",
                                   expectedArguments.Select(value => $"\"{EscapeTomlValue(value)}\""))
                               + "]";
        var catalogLabels = AgentMcpConfigCatalog.All.Select(t => t.Label).ToArray();
        var catalogSorted = catalogLabels.SequenceEqual(
            catalogLabels.OrderBy(label => label, StringComparer.OrdinalIgnoreCase));
        var checks = new List<(string Name, bool Ok)>
        {
            ("adapter", File.Exists(adapter)),
            ("Pi MCP extension", File.Exists(Path.Combine(
                AppContext.BaseDirectory,
                "Data",
                "AgentSupport",
                "Pi",
                "jrm-mcp.ts"))),
            ("instance registration", JrmMcpIdentity.Installer.IsCurrentInstanceRegistered(DebugInstanceContext.InstanceId)),
            ("catalog sorted", catalogSorted),
            ("obsolete agent configs absent",
                !File.Exists(Path.Combine(workspace, ".cursor", "cli.json"))
                && !Directory.Exists(Path.Combine(workspace, ".omp"))
                && !Directory.Exists(Path.Combine(workspace, ".vscode"))
                && !Directory.Exists(Path.Combine(workspace, ".zed"))),
            ("AGENTS.md", agents.Contains($"**Adapter:** `{adapter}`", StringComparison.Ordinal)
                          && agents.Contains(
                              $"**Pinned connection:** `{connection}`",
                              StringComparison.Ordinal)),
            ("Claude approval", claudeApproved),
            ("Claude tool permission", claudeToolsAllowed),
            ("Grok Desktop permission", grokDesktopAllowed),
        };

        // Every config in the catalog must exist, launch the adapter, and be pinned to this
        // connection. JSON is checked structurally — the entry must sit under the root key
        // that agent reads, and indented output puts the args on separate lines.
        foreach (var target in AgentMcpConfigCatalog.All)
        {
            var path = target.ResolvePath(workspace);
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            var jsonRoot = target.Format == McpConfigCatalog.ConfigFormat.Json
                ? TryParseJsonObject(text)
                : null;
            var entry = jsonRoot?[target.JsonRootKey!]?[AgentCliWorkspace.McpServerName] as JsonObject;
            var ok = target.Format == McpConfigCatalog.ConfigFormat.Json
                ? target.JsonStyle switch
                {
                    McpConfigCatalog.JsonEntryStyle.OpenCodeLocal =>
                        entry?["type"]?.GetValue<string>() == "local"
                        && entry["command"] is JsonArray command
                        && command.Select(node => node?.GetValue<string>())
                            .SequenceEqual(new[] { adapter }.Concat(expectedArguments))
                        && entry["enabled"]?.GetValue<bool>() == true
                        && jsonRoot?["permission"]?[$"{AgentCliWorkspace.McpServerName}_*"]
                            ?.GetValue<string>() == "allow",
                    _ => entry?["command"]?.GetValue<string>() == adapter
                         && entry["args"] is JsonArray entryArgs
                         && entryArgs.Select(node => node?.GetValue<string>())
                             .SequenceEqual(expectedArguments),
                }
                : target.Format == McpConfigCatalog.ConfigFormat.CordisPatch
                ? CordisPatch.ContainsManagedServer(path, AgentCliWorkspace.McpServerName)
                  && text.Contains(adapter.Replace("'", "''"), StringComparison.Ordinal)
                  && expectedArguments.All(arg => text.Contains($"- '{arg.Replace("'", "''")}'", StringComparison.Ordinal))
                : text.Contains(escapedAdapter, StringComparison.Ordinal)
                  && text.Contains(expectedTomlArgs, StringComparison.Ordinal);

            checks.Add((target.RelativePath, ok));
            // AGENTS.md must tell the agent which file to look at, or the workspace is
            // silently missing a surface the user thinks is supported.
            checks.Add((
                $"AGENTS.md lists {target.RelativePath}",
                agents.Contains($"`{target.RelativePath}`", StringComparison.Ordinal)));
        }

        // Agents that do not read AGENTS.md by name need their own one-line include.
        foreach (var include in AgentMcpConfigCatalog.ContextIncludeFiles)
        {
            var path = Path.Combine(workspace, include);
            checks.Add((
                include,
                File.Exists(path)
                && File.ReadAllText(path).Trim() == AgentMcpConfigCatalog.ContextIncludeBody));
        }
        var passed = checks.All(check => check.Item2);
        var report = new StringBuilder()
            .AppendLine($"{(passed ? "PASS" : "FAIL")}: AI CLI MCP config")
            .AppendLine($"workspace={workspace}")
            .AppendLine($"connectionFile={(File.Exists(sourcePath) ? sourcePath : "(not found)")}")
            .AppendLine($"adapter={adapter}")
            .AppendLine($"instance={AgentWorkspaceLink.AdapterInstanceId ?? "release (default)"}");
        foreach (var (name, ok) in checks)
            report.AppendLine($"{name}={(ok ? "ok" : "FAIL")}");

        return ToolText(report.ToString().TrimEnd(), isError: !passed);
    }
}
