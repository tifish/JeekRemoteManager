using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JeekTools.Agents;
using GlobalConfigEnvironment = JeekTools.Agents.McpConfigCatalog.GlobalConfigEnvironment;

namespace JeekRemoteManager.Services;

/// <summary>
/// Identity and live endpoint of one terminal tab's agent workspace, as needed to link
/// the connection into an unrelated local project folder.
/// </summary>
/// <param name="WorkspaceDirectory">Absolute workspace folder under <c>AgentWorkspaces</c>.</param>
/// <param name="RelativePath">Tree path of that workspace, session suffix included (<c>vps/bwg (2)</c>).</param>
/// <param name="ConnectionPath">Tree path of the connection itself, no session suffix.</param>
public sealed record AgentWorkspaceLink(
    string WorkspaceDirectory,
    string RelativePath,
    string ConnectionPath,
    string DisplayName,
    string ConnectionKind,
    string Target)
{
    /// <summary>Tree path with forward slashes — used in markers, headings, and slugs.</summary>
    public string NormalizedRelativePath => RelativePath.Replace('\\', '/').Trim('/');

    /// <summary>Connection tree path with forward slashes, passed to the adapter as --connection.</summary>
    public string NormalizedConnectionPath => ConnectionPath.Replace('\\', '/').Trim('/');

    /// <summary>
    /// MCP server name used inside linked projects. Suffixed per connection so several
    /// JeekRemoteManager tabs can be linked into the same project without colliding.
    /// </summary>
    public string ProjectMcpServerName =>
        $"{AgentCliWorkspace.McpServerName}-{AgentProjectLink.Slugify(NormalizedRelativePath)}";

    /// <summary>
    /// Absolute adapter path for generated (machine-local) workspaces. Linked projects do not
    /// write this — they launch <see cref="AgentMcpConfigCatalog.ProjectLauncherFileName"/> so
    /// committed files never contain a username.
    /// </summary>
    public static string AdapterPath =>
        JrmMcpIdentity.App.AdapterPath;

    /// <summary>Debug worktrees route through their path-derived instance; Release is the default.</summary>
    public static string? AdapterInstanceId => DebugInstanceContext.IsDebugBuild ? DebugInstanceContext.InstanceId : null;
}

/// <summary>
/// Writes a JeekRemoteManager connection into an arbitrary local project folder: a marked
/// block in the project's <c>AGENTS.md</c> (and <c>CLAUDE.md</c>) pointing at the tab's agent
/// workspace, plus an MCP server entry in each config listed in
/// <see cref="AgentMcpConfigCatalog"/>. Agents opened in that folder then reach the connection
/// without the user opening the workspace. Unlike the generated workspace, this folder belongs
/// to the user: entries are merged in and removed again, never written over.
///
/// This is a one-shot write, not an association: the MCP entry launches a portable
/// <c>JeekRemoteManagerMcp.cmd</c> next to the project (which expands <c>%LocalAppData%</c>
/// at runtime). Release omits <c>--instance</c> so the files can be committed and talk to
/// the installed app. Debug includes <c>--instance</c> so an agent opened on the folder
/// reaches this worktree instead of a different running instance.
/// </summary>
public static class AgentProjectLink
{
    private const string ApplicationMarker = "application";
    public const string ApplicationMcpServerName = "jeek-remote-manager";

    internal static McpConfigManager Direct => new("JeekRemoteManager", targets: AgentCliCatalog.Runtime.Targets);
    private static McpConfigManager Projects => new("JeekRemoteManager",
        new(AgentMcpConfigCatalog.ProjectLauncherFileName, AgentMcpConfigCatalog.BuildProjectLauncherScript(),
            AgentMcpConfigCatalog.ProjectLauncherMarker),
        ValidateProjectDirectory, AgentCliCatalog.Runtime.Targets);

    internal static McpServerDefinition ApplicationServer => AgentMcpConfigCatalog.Server(ApplicationMcpServerName,
        AgentMcpConfigCatalog.AdapterLaunch.Direct(AgentWorkspaceLink.AdapterPath, null, AgentWorkspaceLink.AdapterInstanceId));

    private static McpServerDefinition PortableServer(AgentWorkspaceLink? link = null) =>
        AgentMcpConfigCatalog.Server(link?.ProjectMcpServerName ?? ApplicationMcpServerName,
            AgentMcpConfigCatalog.AdapterLaunch.PortableProject(link?.NormalizedConnectionPath,
                AgentWorkspaceLink.AdapterInstanceId, link?.NormalizedRelativePath));

    public static string WriteInto(AgentWorkspaceLink link, string projectDirectory,
        IReadOnlyCollection<string>? selectedTargetPaths = null)
    {
        var project = NormalizeDirectory(projectDirectory);
        if (string.Equals(project, NormalizeDirectory(link.WorkspaceDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Pick a project folder outside the JeekRemoteManager agent workspaces.");
        return Projects.WriteProject(project, PortableServer(link),
            BuildReferenceBlock(link, McpConfigManager.ResolveTargets(selectedTargetPaths, AgentMcpConfigCatalog.All)),
            selectedTargetPaths, link.NormalizedRelativePath);
    }

    public static string RemoveFrom(AgentWorkspaceLink link, string projectDirectory) =>
        Projects.RemoveProject(projectDirectory, PortableServer(link), link.NormalizedRelativePath);

    public static string WriteApplicationInto(string projectDirectory,
        IReadOnlyCollection<string>? selectedTargetPaths = null) =>
        Projects.WriteProject(projectDirectory, PortableServer(),
            BuildApplicationReferenceBlock(true, McpConfigManager.ResolveTargets(selectedTargetPaths, AgentMcpConfigCatalog.All)),
            selectedTargetPaths, ApplicationMarker);

    public static string RemoveApplicationFrom(string projectDirectory) =>
        Projects.RemoveProject(projectDirectory, PortableServer(), ApplicationMarker);

    internal static AgentWorkspaceContent ApplicationWorkspace() =>
        new(AgentCliWorkspace.ApplicationWorkspaceFolderName, BuildApplicationReferenceBlock(false),
            ApplicationServer, MergeMarker: ApplicationMarker);

    public static IReadOnlyList<string> ListWrittenTargetPaths(string projectDirectory, string serverName) =>
        McpConfigManager.ListWrittenTargetPaths(projectDirectory, serverName, AgentMcpConfigCatalog.All);

    public static IReadOnlyList<string> ListWrittenApplicationTargetPaths(string projectDirectory) =>
        ListWrittenTargetPaths(projectDirectory, ApplicationMcpServerName);

    public static IReadOnlyList<string> ListWrittenGlobalApplicationTargetIds(GlobalConfigEnvironment? environment = null) =>
        McpConfigManager.ListGlobalTargets(ApplicationMcpServerName, environment, AgentMcpConfigCatalog.GlobalAll);

    public static IReadOnlyList<string> WriteGlobalApplication(
        IReadOnlyCollection<string>? selectedTargetIds = null, GlobalConfigEnvironment? environment = null) =>
        Direct.WriteGlobal(ApplicationServer, selectedTargetIds, environment, ApplicationMarker);

    public static void RemoveGlobalApplication(GlobalConfigEnvironment? environment = null) =>
        Direct.RemoveGlobal(ApplicationServer, environment, ApplicationMarker);

    private static string BuildReferenceBlock(
        AgentWorkspaceLink link,
        IReadOnlyList<McpConfigCatalog.Target>? targets = null)
    {
        var relative = link.NormalizedRelativePath;
        var connection = link.NormalizedConnectionPath;
        var server = link.ProjectMcpServerName;
        var sb = new StringBuilder();
        sb.Append("## Remote server via JeekRemoteManager — `").Append(relative).Append("`\n\n");
        sb.Append("JeekRemoteManager keeps an interactive **")
          .Append(link.ConnectionKind)
          .Append("** session open for **")
          .Append(link.DisplayName)
          .Append("** (`")
          .Append(link.Target)
          .Append("`) and exposes it to you through the **")
          .Append(server)
          .Append("** MCP server configured in this project.\n\n");
        sb.Append("- Use the `").Append(server).Append("` tools (`terminal_run`, `terminal_status`, ")
          .Append("`terminal_scrollback`, `file_upload`, `file_download`, …) for anything that must run ")
          .Append("on that server. They drive the already-open shell — same cwd, same environment — ")
          .Append("and do not open a new SSH session.\n");
        sb.Append("- This server is pinned to `").Append(connection).Append('`');
        if (!string.Equals(relative, connection, StringComparison.OrdinalIgnoreCase))
            sb.Append(" (session `").Append(relative).Append("`)");
        sb.Append(", so you can omit the `connection` argument. If no tab is open for it, call ")
          .Append("`session_open` first; `session_list` shows what is live.\n");
        sb.Append("- Your built-in shell and file tools run on the **local machine** and on **this ")
          .Append("project folder**, never on the remote server. Never assume a local command reaches it.\n");
        sb.Append("- Master passwords and two-factor codes are typed by the user in that window; ")
          .Append("stored passwords are write-only and no tool ever returns a password or encrypted blob.\n");
        sb.Append("- Full operating rules and tool table for this connection:\n  `")
          .Append(PortableWorkspaceAgentsPath(relative)).Append("`\n");
        sb.Append("- The configs below launch `")
          .Append(AgentMcpConfigCatalog.ProjectLauncherFileName)
          .Append("` (which expands `%LocalAppData%` at runtime) so they can be committed and ")
          .Append("work on every computer. There is no URL to expire. JeekRemoteManager rewrites ")
          .Append("this block — do not edit it by hand.\n\n");
        foreach (var line in McpConfigCatalog.DocTableLines(targets ?? AgentMcpConfigCatalog.All))
            sb.Append(line).Append('\n');
        return sb.ToString();
    }

    private static string BuildApplicationReferenceBlock(
        bool portable,
        IReadOnlyList<McpConfigCatalog.Target>? targets = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Control JeekRemoteManager through MCP");
        sb.AppendLine();
        sb.Append("JeekRemoteManager exposes its whole application through the **")
          .Append(ApplicationMcpServerName)
          .AppendLine("** MCP server configured in this project.");
        sb.AppendLine();
        sb.AppendLine("- Start with `connection_list` to inspect saved SSH, WSL, and RDP connections.");
        sb.AppendLine("- Use `session_list` and `session_open` to find or open terminal tabs, then pass the returned session or connection to `terminal_status`, `terminal_run`, file-transfer, and monitor tools.");
        sb.AppendLine("- Use `terminal_run_batch` with explicit connection paths when the same command must run across several SSH/WSL connections.");
        sb.AppendLine("- This application-wide server is not pinned to one connection. It can manage the connection tree and control any open or saved connection, subject to the tool's confirmation rules.");
        sb.AppendLine("- Passwords and two-factor codes are entered in that window and are never returned by MCP tools.");
        sb.AppendLine(portable
            ? "- The configs below launch `"
              + AgentMcpConfigCatalog.ProjectLauncherFileName
              + "` (which expands `%LocalAppData%` at runtime) so they can be committed and work on every computer. There is no URL, port, or token to expire."
            : "- The local adapter starts JeekRemoteManager if needed and talks to it over a named pipe; there is no URL, port, or token to expire.");
        sb.AppendLine();
        foreach (var line in McpConfigCatalog.DocTableLines(targets ?? AgentMcpConfigCatalog.All))
            sb.AppendLine(line);
        return sb.ToString();
    }

    private static string NormalizeDirectory(string path) =>
        Path.GetFullPath(path.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void ValidateProjectDirectory(string project)
    {
        if (IsInsideWorkspaceRoot(project))
        {
            throw new InvalidOperationException(
                "Pick a project folder outside the JeekRemoteManager agent workspaces.");
        }

        // This repository already has Debug MCP (JeekRemoteManagerDebugMcp.cmd). Product
        // configs belong in the user's own projects, not in the development tree.
        if (AgentMcpConfigCatalog.ProjectLooksLikeJeekRemoteManagerWorktree(project))
        {
            throw new InvalidOperationException(
                "This folder is a JeekRemoteManager worktree and already has Debug MCP. "
                + "Write product MCP configs into a different project.");
        }
    }

    private static bool IsInsideWorkspaceRoot(string path)
    {
        var root = NormalizeDirectory(AgentCliWorkspace.RootPath);
        return string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Per-connection workspace doc using <c>%LocalAppData%</c> instead of an expanded username
    /// path, so a committed AGENTS.md block still points at the right file on every computer.
    /// </summary>
    internal static string PortableWorkspaceAgentsPath(string relativePath) =>
        @"%LocalAppData%\"
        + AgentCliWorkspace.RootRelativePath + @"\"
        + relativePath.Replace('/', '\\').Trim('\\')
        + @"\AGENTS.md";

    /// <summary>Connection path to a TOML/MCP-safe suffix: <c>vps/bwg (2)</c> → <c>vps-bwg-2</c>.</summary>
    internal static string Slugify(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
            else if (c is '_')
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "connection" : slug;
    }
}
