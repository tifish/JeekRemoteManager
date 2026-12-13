using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JeekRemoteManager.Models;
using JeekTools.Agents;

namespace JeekRemoteManager.Services;

public sealed record AgentCliDescriptor(AgentCliKind Kind, string Label,
    IReadOnlyDictionary<AgentSurface, AgentProviderInfo> Surfaces)
{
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
    public static AgentRuntime Runtime { get; } = WindowsAgents.Create(piExtension: PiExtension);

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

    public static IReadOnlyList<AgentCliDescriptor> Discover(bool refresh = false)
    {
        var snapshot = Runtime.DiscoverAsync(refresh).GetAwaiter().GetResult();
        return Runtime.Catalog.Providers.Cast<WindowsAgentProvider>().Select(provider =>
            new AgentCliDescriptor(provider.Kind, provider.Descriptor.DisplayName,
                snapshot.Where(info => info.Provider == provider.Descriptor).ToDictionary(i => i.Surface.Surface))).ToArray();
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
        Runtime.Catalog[WindowsAgents.Id(kind)].Descriptor.Surfaces.SelectMany(s => s.LaunchModes)
            .Select(mode => mode switch
            {
                AgentLaunchMode.ExternalTerminal => AgentCliRunMode.WindowsTerminal,
                AgentLaunchMode.Desktop => AgentCliRunMode.Desktop,
                AgentLaunchMode.Ide => AgentCliRunMode.Ide,
                _ => AgentCliRunMode.Cli
            }).ToArray();

    public static bool SupportsDesktop(AgentCliKind kind) => RunModesFor(kind).Contains(AgentCliRunMode.Desktop);
}
