using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Agents;

namespace JeekRemoteManager.Services;

public static class AgentMcpConfigCatalog
{
    public static IReadOnlyList<McpConfigCatalog.Target> All => AgentCliCatalog.Runtime.Targets.Projects;
    public static IReadOnlyList<McpConfigCatalog.GlobalTarget> GlobalAll => AgentCliCatalog.Runtime.Targets.Globals;

    /// <summary>
    /// Global targets to show in the UI: targets that declare <c>RequiresProvider</c> stay hidden
    /// when that provider is not detected on this machine, unless the target already contains our
    /// MCP entry (so the user can still see and remove it).
    /// </summary>
    public static IReadOnlyList<McpConfigCatalog.GlobalTarget> VisibleGlobalTargets(
        McpConfigCatalog.GlobalConfigEnvironment? environment = null,
        AgentRuntime? runtime = null)
    {
        runtime ??= AgentCliCatalog.Runtime;
        var globals = runtime.Targets.Globals;
        if (!globals.Any(t => !string.IsNullOrWhiteSpace(t.RequiresProvider)))
            return globals;

        var availableProviders = AgentCliCatalog.Discover(runtime: runtime)
            .Where(p => p.IsAvailable)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? writtenIds = null;
        return globals.Where(target =>
        {
            if (string.IsNullOrWhiteSpace(target.RequiresProvider)
                || availableProviders.Contains(target.RequiresProvider))
                return true;
            writtenIds ??= McpConfigManager.ListGlobalTargets(
                    AgentProjectLink.ApplicationMcpServerName, environment, globals)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return writtenIds.Contains(target.Id);
        }).ToArray();
    }
    public static IReadOnlyList<string> ContextIncludeFiles => McpConfigCatalog.ContextIncludeFiles;
    public const string ContextIncludeBody = McpConfigCatalog.ContextIncludeBody;
    public static string DefaultT3AntigravityInstanceHash => McpConfigCatalog.DefaultT3AntigravityInstanceHash;
    public static string ComputeT3ProviderInstanceHash(string id) => McpConfigCatalog.ComputeT3ProviderInstanceHash(id);

    internal static McpServerDefinition Server(string name, McpStdioCommand launch) =>
        new(name, launch, new(McpApprovalMode.AllowServer));

    /// <summary>
    /// Launcher written into a linked project. Agents run this script instead of an expanded
    /// <c>C:\Users\…</c> path so the files can be committed and work on every machine.
    /// </summary>
    public const string ProjectLauncherFileName = "JeekRemoteManagerMcp.cmd";

    /// <summary>Relative command agents pass to <c>cmd /c</c> from the project root.</summary>
    public const string ProjectLauncherRelativeCommand = @".\" + ProjectLauncherFileName;

    /// <summary>Comment that marks a launcher we wrote and may delete on unlink.</summary>
    public const string ProjectLauncherMarker = "Portable JeekRemoteManager product MCP adapter";

    /// <summary>
    /// How one MCP config launches the adapter. Generated workspaces use the absolute
    /// per-user exe; linked projects use <c>cmd /c .\JeekRemoteManagerMcp.cmd</c> so nothing
    /// in the committed files contains a username.
    /// </summary>
    public static class AdapterLaunch
    {
        /// <summary>Absolute exe plus optional <c>--instance</c> / <c>--connection</c> / <c>--session</c>.</summary>
        public static McpStdioCommand Direct(
            string adapterPath,
            string? connectionPath,
            string? instanceId = null,
            string? sessionId = null) =>
            new(adapterPath, ToArgumentList(connectionPath, instanceId, sessionId));

        /// <summary>
        /// Portable project launch: <c>cmd /c .\JeekRemoteManagerMcp.cmd</c> plus optional
        /// <c>--instance</c> / <c>--connection</c> / <c>--session</c>. Release omits <c>--instance</c> so the
        /// committed files talk to the installed app; Debug includes it so agents opened on
        /// the folder reach the worktree that wrote the config, not a different instance.
        /// </summary>
        public static McpStdioCommand PortableProject(
            string? connectionPath,
            string? instanceId = null,
            string? sessionId = null)
        {
            var args = new List<string> { "/c", ProjectLauncherRelativeCommand };
            args.AddRange(ToArgumentList(connectionPath, instanceId, sessionId));
            return new("cmd", args, ".");
        }
    }

    /// <summary>
    /// True when <paramref name="projectDirectory"/> is a JeekRemoteManager worktree: the
    /// debug launcher at the root is unique to this repository. Those folders already have
    /// Debug MCP and must not receive product MCP configs.
    /// </summary>
    public static bool ProjectLooksLikeJeekRemoteManagerWorktree(string projectDirectory) =>
        File.Exists(Path.Combine(projectDirectory, "JeekRemoteManagerDebugMcp.cmd"));

    /// <summary>
    /// Batch script that expands <c>%LocalAppData%</c> at launch so a linked project can
    /// commit the file and run it on every computer.
    /// </summary>
    public static string BuildProjectLauncherScript()
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.Append("rem ").Append(ProjectLauncherMarker).AppendLine(".");
        sb.AppendLine("rem Uses %LocalAppData% so this file can be committed and works on every computer.");
        sb.AppendLine(@"set ""ADAPTER=%LocalAppData%\JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe""");
        sb.AppendLine();
        sb.AppendLine(@"if not exist ""%ADAPTER%"" (");
        sb.AppendLine("  echo The fixed JeekRemoteManager MCP adapter is not installed at: 1>&2");
        sb.AppendLine("  echo   %ADAPTER% 1>&2");
        sb.AppendLine("  echo Launch JeekRemoteManager once, then retry. 1>&2");
        sb.AppendLine("  exit /b 1");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine(@"""%ADAPTER%"" %*");
        return sb.ToString();
    }

    /// <summary>
    /// The stdio entry every JSON config uses: launch the local adapter, optionally pinned to one
    /// connection. Omitting <paramref name="connectionPath"/> exposes the application-wide product
    /// MCP surface. There is no URL, port, or token here, so the file stays valid across restarts.
    /// </summary>
    public static JsonObject BuildJsonEntry(
        string adapterPath,
        string? connectionPath,
        string? instanceId = null,
        string? sessionId = null) =>
        McpConfigCatalog.BuildStdioEntry(AdapterLaunch.Direct(adapterPath, connectionPath, instanceId, sessionId));

    private static IReadOnlyList<string> ToArgumentList(
        string? connectionPath,
        string? instanceId,
        string? sessionId = null)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            args.Add("--instance");
            args.Add(instanceId);
        }
        if (!string.IsNullOrWhiteSpace(connectionPath))
        {
            args.Add("--connection");
            args.Add(connectionPath);
        }
        if (!string.IsNullOrWhiteSpace(sessionId)
            && !string.Equals(sessionId, connectionPath, StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--session");
            args.Add(sessionId);
        }

        return args;
    }
}
