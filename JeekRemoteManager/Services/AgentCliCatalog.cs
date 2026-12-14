using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JeekRemoteManager.Models;
using JeekTools.Agents;
using JeekTools;
using ZLogger;

namespace JeekRemoteManager.Services;

public sealed record AgentCliDescriptor(AgentCliKind Kind, string Label,
    IReadOnlyDictionary<AgentSurface, AgentProviderInfo> Surfaces)
{
    public string Id => Surfaces.Values.FirstOrDefault()?.Provider.Id ?? "";
    public static AgentCliDescriptor? Preferred(IEnumerable<AgentCliDescriptor> providers, string? preference) =>
        providers.FirstOrDefault(p => p.Id.Equals(preference, StringComparison.OrdinalIgnoreCase))
        ?? providers.FirstOrDefault(p => p.MatchesLabel(preference));

    private bool MatchesLabel(string? preference) =>
        Label.Equals(preference, StringComparison.OrdinalIgnoreCase)
        || Kind != AgentCliKind.Custom && (Kind.ToString().Equals(preference, StringComparison.OrdinalIgnoreCase)
            || AgentCliCatalog.LegacyLabels.GetValueOrDefault(Id)?.Equals(preference, StringComparison.OrdinalIgnoreCase) == true);

    public AgentProviderInfo? SurfaceFor(AgentCliRunMode mode) =>
        Surfaces.GetValueOrDefault(AgentCliCatalog.SurfaceKindFor(mode));
    public bool IsAvailable => Surfaces.Values.Any(surface => surface.IsAvailable);
}

/// <summary>Adapts persisted panel modes and the two product tool sets to the public runtime.</summary>
public static class AgentCliCatalog
{
    /// <summary>
    /// Remote tools pre-approved when launching an agent.
    /// </summary>
    private static readonly string[] RemoteToolNames =
    [
        "terminal_run",
        "terminal_interrupt",
        "terminal_reconnect",
        "terminal_status",
        "terminal_scrollback",
        "terminal_send_keys",
        "connection_get",
        "session_list",
        "session_open",
        "monitor_snapshot",
        "file_upload",
        "file_download",
    ];

    private static readonly string PiExtension = Path.Combine(AppContext.BaseDirectory,
        "Data", "AgentSupport", "Pi", "jrm-mcp.ts");
    internal static readonly Dictionary<string, string?> LegacyLabels =
        AgentRegistryConfig.Defaults.Providers.ToDictionary(p => p.Id, p => p.DisplayName);
    private static readonly object Gate = new();
    private static (string Path, DateTime Modified, long Size) _stamp;
    private static AgentRuntime? _runtime;

    public static AgentRuntime Runtime
    {
        get
        {
            lock (Gate)
            {
                var file = new FileInfo(Path.Combine(DebugInstanceContext.Info.ConfigRoot, "Agents.json"));
                var stamp = (file.FullName, file.LastWriteTimeUtc, file.Exists ? file.Length : -1L);
                if (_runtime != null && stamp == _stamp) return _runtime;
                _stamp = stamp;
                return _runtime = LoadRuntime(file.FullName, ex =>
                    LogManager.CreateLogger(nameof(AgentCliCatalog)).ZLogWarning(ex,
                        $"Cannot load {file.FullName}, using built-in agents."));
            }
        }
    }

    internal static AgentRuntime LoadRuntime(string path, Action<Exception> report)
    {
        try
        {
            var store = new JsonFileAgentConfigStore(path);
            if (!File.Exists(store.FilePath)) return WindowsAgents.Create(piExtension: PiExtension);
            var runtime = WindowsAgents.Create(piExtension: PiExtension, store: store);
            // Reject invalid global templates before the dialog or writer starts resolving targets.
            foreach (var target in runtime.Targets.Globals)
                _ = target.ResolvePaths();
            runtime.DiscoverAsync().GetAwaiter().GetResult();
            return runtime;
        }
        catch (Exception ex)
        {
            report(ex);
            return WindowsAgents.Create(piExtension: PiExtension);
        }
    }

    internal static McpServerDefinition Server(bool connection, AgentWorkspaceLink? link = null)
    {
        var session = link?.NormalizedRelativePath != link?.NormalizedConnectionPath
            ? link?.NormalizedRelativePath : null;
        var command = connection
            ? AgentMcpConfigCatalog.AdapterLaunch.Direct(AgentWorkspaceLink.AdapterPath,
                link?.NormalizedConnectionPath, AgentWorkspaceLink.AdapterInstanceId, session)
            : AgentProjectLink.ApplicationServer.Command;
        return new(connection ? AgentCliWorkspace.McpServerName : AgentProjectLink.ApplicationMcpServerName,
            command, new(McpApprovalMode.AllowServer, connection ? RemoteToolNames : ProductMcpContract.ToolNames));
    }

    public static IReadOnlyList<string> BuildInteractiveArguments(AgentCliKind kind) =>
        WindowsAgents.BuildInteractiveArguments(kind, Server(true), PiExtension);

    public static IReadOnlyList<AgentCliDescriptor> Discover(bool refresh = false, AgentRuntime? runtime = null)
    {
        runtime ??= Runtime;
        var snapshot = runtime.DiscoverAsync(refresh).GetAwaiter().GetResult();
        return runtime.Catalog.Providers.Cast<WindowsAgentProvider>()
            .Select(provider => (
                Provider: provider.Descriptor,
                Descriptor: new AgentCliDescriptor(provider.Kind, provider.Descriptor.DisplayName,
                    snapshot.Where(info => info.Provider == provider.Descriptor).ToDictionary(i => i.Surface.Surface))))
            .Where(item => !item.Provider.HideWhenUnavailable || item.Descriptor.IsAvailable)
            .Select(item => item.Descriptor)
            .ToArray();
    }

    public static AgentLaunchMode Mode(AgentCliRunMode mode) => mode switch
    {
        AgentCliRunMode.WindowsTerminal => AgentLaunchMode.ExternalTerminal,
        AgentCliRunMode.Desktop => AgentLaunchMode.Desktop,
        AgentCliRunMode.Ide => AgentLaunchMode.Ide,
        _ => AgentLaunchMode.EmbeddedTerminal
    };

    public static AgentSurface SurfaceKindFor(AgentCliRunMode mode) => mode switch
    {
        AgentCliRunMode.Desktop => AgentSurface.Desktop,
        AgentCliRunMode.Ide => AgentSurface.Ide,
        _ => AgentSurface.Terminal
    };

    public static IReadOnlyList<AgentCliRunMode> RunModesFor(AgentCliKind kind) =>
        Modes(Runtime.Catalog.Providers.FirstOrDefault(p => p.Descriptor.Id == WindowsAgents.Id(kind))
            ?.Descriptor.Surfaces ?? []);

    public static IReadOnlyList<AgentCliRunMode> RunModesFor(AgentCliDescriptor provider) =>
        provider.Surfaces.Count == 0 ? [AgentCliRunMode.Cli] :
            Modes(provider.Surfaces.Values.First().Provider.Surfaces);

    private static IReadOnlyList<AgentCliRunMode> Modes(IEnumerable<AgentSurfaceDescriptor> surfaces) =>
        surfaces.SelectMany(s => s.LaunchModes).Distinct()
            .Select(mode => mode switch
            {
                AgentLaunchMode.ExternalTerminal => AgentCliRunMode.WindowsTerminal,
                AgentLaunchMode.Desktop => AgentCliRunMode.Desktop,
                AgentLaunchMode.Ide => AgentCliRunMode.Ide,
                _ => AgentCliRunMode.Cli
            }).ToArray();

    public static bool SupportsDesktop(AgentCliDescriptor provider) => RunModesFor(provider).Contains(AgentCliRunMode.Desktop);
    public static bool SupportsDesktop(AgentCliKind kind) => RunModesFor(kind).Contains(AgentCliRunMode.Desktop);

    public static bool UsesAsyncDesktopLauncher(AgentCliDescriptor provider, AgentRuntime? runtime = null) =>
        (runtime ?? Runtime).Catalog.Providers.OfType<WindowsAgentProvider>()
            .FirstOrDefault(p => p.Descriptor.Id.Equals(provider.Id, StringComparison.OrdinalIgnoreCase))
            ?.DesktopAppProfile is not null;
}
