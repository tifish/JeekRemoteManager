using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
        McpAdapterRegistry.AdapterPath;

    /// <summary>Debug worktrees route through their path-derived instance; Release is the default.</summary>
    public static string? AdapterInstanceId => McpAdapterRegistration.ConfigInstanceId;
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
    private const string BlockLabel = "JeekRemoteManager link";
    private const string ApplicationMarker = "application";

    /// <summary>MCP server name used for the unpinned, application-wide product surface.</summary>
    public const string ApplicationMcpServerName = "jeek-remote-manager";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes the reference block and MCP configs into <paramref name="projectDirectory"/>.
    /// Re-running replaces the block in place. When
    /// <paramref name="selectedTargetPaths"/> is set, only those catalog files are
    /// written and every other JeekRemoteManager entry is removed. An empty list
    /// removes the link entirely. Returns the normalized project path.
    /// </summary>
    public static string WriteInto(
        AgentWorkspaceLink link,
        string projectDirectory,
        IReadOnlyCollection<string>? selectedTargetPaths = null)
    {
        var project = NormalizeDirectory(projectDirectory);
        var workspace = NormalizeDirectory(link.WorkspaceDirectory);
        ValidateProjectDirectory(project, workspace);
        var selected = ResolveTargets(selectedTargetPaths);
        if (selected.Count == 0)
        {
            RemoveBlocks(project, link.NormalizedRelativePath, link.ProjectMcpServerName);
            return project;
        }

        var sessionId = string.Equals(
            link.NormalizedRelativePath,
            link.NormalizedConnectionPath,
            StringComparison.OrdinalIgnoreCase)
            ? null
            : link.NormalizedRelativePath;

        Apply(
            project,
            link.NormalizedRelativePath,
            link.ProjectMcpServerName,
            BuildReferenceBlock(link, selected),
            link.NormalizedConnectionPath,
            sessionId,
            portable: true,
            selected);
        return project;
    }

    /// <summary>
    /// Takes this connection's block and MCP entry back out of a project folder. Everything
    /// the project had before is preserved; files that existed only for us are deleted.
    /// </summary>
    public static string RemoveFrom(AgentWorkspaceLink link, string projectDirectory)
    {
        var project = NormalizeDirectory(projectDirectory);
        if (Directory.Exists(project))
            RemoveBlocks(project, link.NormalizedRelativePath, link.ProjectMcpServerName);
        return project;
    }

    /// <summary>
    /// Writes the application-wide product MCP entry into a local project. Unlike
    /// <see cref="WriteInto"/>, the adapter is not pinned to a connection, so the agent can browse
    /// and manage the whole connection tree and address any terminal session.
    /// </summary>
    public static string WriteApplicationInto(
        string projectDirectory,
        IReadOnlyCollection<string>? selectedTargetPaths = null)
    {
        var project = NormalizeDirectory(projectDirectory);
        ValidateProjectDirectory(project);
        var selected = ResolveTargets(selectedTargetPaths);
        if (selected.Count == 0)
        {
            RemoveBlocks(project, ApplicationMarker, ApplicationMcpServerName);
            return project;
        }

        Apply(
            project,
            ApplicationMarker,
            ApplicationMcpServerName,
            BuildApplicationReferenceBlock(portable: true, selected),
            connectionPath: null,
            sessionId: null,
            portable: true,
            selected);
        return project;
    }

    /// <summary>
    /// Writes the same application-wide context into a directory owned by
    /// <see cref="AgentCliWorkspace"/>. Kept internal so external project-link actions still
    /// reject generated workspace paths and cannot accidentally link a workspace to itself.
    /// </summary>
    internal static void WriteApplicationWorkspace(
        string workspaceDirectory)
    {
        var project = NormalizeDirectory(workspaceDirectory);
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException(project);
        Apply(
            project,
            ApplicationMarker,
            ApplicationMcpServerName,
            BuildApplicationReferenceBlock(portable: false),
            connectionPath: null,
            sessionId: null,
            portable: false,
            AgentMcpConfigCatalog.All);
    }

    /// <summary>
    /// Catalog relative paths that already contain this connection's MCP server.
    /// Missing or unreadable files are treated as not written.
    /// </summary>
    public static IReadOnlyList<string> ListWrittenTargetPaths(
        string projectDirectory,
        string serverName)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            return [];

        var project = NormalizeDirectory(projectDirectory);
        var written = new List<string>();
        foreach (var target in AgentMcpConfigCatalog.All)
        {
            if (ContainsServer(project, target, serverName))
                written.Add(target.RelativePath);
        }

        return written;
    }

    /// <summary>Catalog relative paths that already contain the application-wide MCP server.</summary>
    public static IReadOnlyList<string> ListWrittenApplicationTargetPaths(string projectDirectory) =>
        ListWrittenTargetPaths(projectDirectory, ApplicationMcpServerName);

    /// <summary>Removes only the application-wide block and MCP entry from a project.</summary>
    public static string RemoveApplicationFrom(string projectDirectory)
    {
        var project = NormalizeDirectory(projectDirectory);
        if (Directory.Exists(project))
            RemoveBlocks(project, ApplicationMarker, ApplicationMcpServerName);
        return project;
    }

    /// <summary>
    /// Global catalog IDs whose user-level config file currently contains the application-wide
    /// JeekRemoteManager MCP server. Missing or unreadable files are treated as not written.
    /// </summary>
    public static IReadOnlyList<string> ListWrittenGlobalApplicationTargetIds(
        AgentMcpConfigCatalog.GlobalConfigEnvironment? environment = null)
    {
        var env = environment ?? AgentMcpConfigCatalog.GlobalConfigEnvironment.Current;
        var written = new List<string>();
        foreach (var target in AgentMcpConfigCatalog.GlobalAll)
        {
            if (ContainsGlobalServer(target, env, ApplicationMcpServerName))
                written.Add(target.Id);
        }

        return written;
    }

    /// <summary>
    /// Writes the application-wide product MCP entry into the selected user-level global agent
    /// configs and removes it from unselected ones. Unlike project links, global configs are
    /// machine-local and run from any working directory, so they launch the fixed per-user
    /// adapter directly without creating <c>AGENTS.md</c> or a portable <c>.cmd</c> launcher.
    /// Other settings in each file are preserved; parent directories are never deleted.
    /// </summary>
    public static IReadOnlyList<string> WriteGlobalApplication(
        IReadOnlyCollection<string>? selectedTargetIds = null,
        AgentMcpConfigCatalog.GlobalConfigEnvironment? environment = null)
    {
        var env = environment ?? AgentMcpConfigCatalog.GlobalConfigEnvironment.Current;
        var selected = ResolveGlobalTargets(selectedTargetIds);
        var keep = selected.ToHashSet();
        var launch = AgentMcpConfigCatalog.AdapterLaunch.Direct(
            AgentWorkspaceLink.AdapterPath,
            connectionPath: null,
            instanceId: AgentWorkspaceLink.AdapterInstanceId);

        foreach (var target in selected)
        {
            var shape = target.AsTarget();
            foreach (var path in target.ResolvePaths(env))
            {
                if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
                {
                    MergeMcpJson(
                        path,
                        shape,
                        ApplicationMcpServerName,
                        AgentMcpConfigCatalog.BuildJsonEntry(shape, launch));
                }
                else
                {
                    UpsertTomlBlock(
                        path,
                        ApplicationMarker,
                        AgentMcpConfigCatalog.BuildTomlEntry(shape, ApplicationMcpServerName, launch));
                }
            }
        }

        foreach (var target in AgentMcpConfigCatalog.GlobalAll)
        {
            if (keep.Contains(target))
                continue;
            RemoveGlobalTargetEntry(target, env);
        }

        return selected.Select(target => target.Id).ToArray();
    }

    /// <summary>
    /// Removes the application-wide JeekRemoteManager MCP entry from every supported user-level
    /// global config while preserving all other settings and folders.
    /// </summary>
    public static void RemoveGlobalApplication(
        AgentMcpConfigCatalog.GlobalConfigEnvironment? environment = null)
    {
        var env = environment ?? AgentMcpConfigCatalog.GlobalConfigEnvironment.Current;
        foreach (var target in AgentMcpConfigCatalog.GlobalAll)
            RemoveGlobalTargetEntry(target, env);
    }

    private static IReadOnlyList<AgentMcpConfigCatalog.GlobalTarget> ResolveGlobalTargets(
        IReadOnlyCollection<string>? selectedTargetIds)
    {
        if (selectedTargetIds is null)
            return AgentMcpConfigCatalog.GlobalAll;

        var selected = new HashSet<string>(selectedTargetIds, StringComparer.OrdinalIgnoreCase);
        return AgentMcpConfigCatalog.GlobalAll
            .Where(target => selected.Contains(target.Id))
            .ToArray();
    }

    private static bool ContainsGlobalServer(
        AgentMcpConfigCatalog.GlobalTarget target,
        AgentMcpConfigCatalog.GlobalConfigEnvironment environment,
        string serverName)
    {
        var paths = target.ResolvePaths(environment);
        if (paths.Count == 0)
            return false;

        foreach (var path in paths)
        {
            if (!File.Exists(path))
                return false;

            if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
            {
                var root = ParseJsonObject(path);
                if (root?[target.JsonRootKey!] is not JsonObject servers || servers[serverName] is null)
                    return false;
            }
            else if (!ReadTextOrEmpty(path).Contains(
                         $"[mcp_servers.{serverName}]",
                         StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void RemoveGlobalTargetEntry(
        AgentMcpConfigCatalog.GlobalTarget target,
        AgentMcpConfigCatalog.GlobalConfigEnvironment environment)
    {
        var shape = target.AsTarget();
        foreach (var path in target.ResolvePaths(environment))
        {
            if (!File.Exists(path))
                continue;

            if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
            {
                RemoveMcpJsonServer(path, shape, ApplicationMcpServerName);
            }
            else
            {
                RemoveTomlBlock(path, ApplicationMarker);
                DeleteIfEmpty(path, removeEmptyFolder: false);
            }
        }
    }

    private static void Apply(
        string projectDirectory,
        string marker,
        string serverName,
        string body,
        string? connectionPath,
        string? sessionId,
        bool portable,
        IReadOnlyList<AgentMcpConfigCatalog.Target> selected)
    {
        UpsertMarkdownBlock(Path.Combine(projectDirectory, "AGENTS.md"), marker, body);

        // Agents with their own context file name (Claude) do not read AGENTS.md by
        // themselves. Create the same thin include the workspace uses when the project has none;
        // otherwise only duplicate the block when that file does not already import AGENTS.md.
        foreach (var include in AgentMcpConfigCatalog.ContextIncludeFiles)
        {
            var path = Path.Combine(projectDirectory, include);
            if (!File.Exists(path))
                File.WriteAllText(path, AgentMcpConfigCatalog.ContextIncludeBody + "\n", Utf8);
            else if (!ImportsAgentsMd(ReadTextOrEmpty(path)))
                UpsertMarkdownBlock(path, marker, body);
        }

        WriteProjectMcpConfigs(
            projectDirectory,
            marker,
            serverName,
            connectionPath,
            sessionId,
            portable,
            selected);
        RemoveUnselectedTargets(projectDirectory, marker, serverName, selected);
        TryDeleteUnusedProjectLauncher(projectDirectory);
    }

    /// <summary>
    /// Leaves the project as it was before: the block and MCP entry go, and files or folders
    /// that exist only because we wrote them are deleted instead of left behind empty.
    /// </summary>
    private static void RemoveBlocks(string projectDirectory, string marker, string serverName)
    {
        var agentsPath = Path.Combine(projectDirectory, "AGENTS.md");
        RemoveMarkdownBlock(agentsPath, marker);
        DeleteIfEmpty(agentsPath);

        // An include file still holding nothing but the line we created is ours to remove
        // once no JeekRemoteManager link blocks remain in AGENTS.md.
        var hasRemainingLink = ReadTextOrEmpty(agentsPath)
            .Contains($"<!-- BEGIN {BlockLabel}:", StringComparison.Ordinal);
        foreach (var include in AgentMcpConfigCatalog.ContextIncludeFiles)
        {
            var path = Path.Combine(projectDirectory, include);
            RemoveMarkdownBlock(path, marker);
            if (!hasRemainingLink && ReadTextOrEmpty(path).Trim() == AgentMcpConfigCatalog.ContextIncludeBody)
                TryDeleteFile(path);
            DeleteIfEmpty(path);
        }

        foreach (var target in AgentMcpConfigCatalog.All)
        {
            var path = target.ResolvePath(projectDirectory);
            if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
            {
                // Drops the file itself when our entry was all it held; the folder may still
                // be the project's own (e.g. .cursor), so only remove it once it is empty.
                RemoveMcpJsonServer(path, target, serverName);
                if (target.HasOwnFolder)
                    TryDeleteEmptyFolder(path);
            }
            else
            {
                RemoveTomlBlock(path, marker);
                DeleteIfEmpty(path, removeEmptyFolder: target.HasOwnFolder);
            }
        }

        TryDeleteUnusedProjectLauncher(projectDirectory);
    }

    /// <summary>
    /// Drops the portable launcher once no MCP config still points at it. Customized scripts
    /// (missing our marker) are left alone.
    /// </summary>
    private static void TryDeleteUnusedProjectLauncher(string projectDirectory)
    {
        var path = Path.Combine(projectDirectory, AgentMcpConfigCatalog.ProjectLauncherFileName);
        if (!File.Exists(path)
            || !AgentMcpConfigCatalog.IsGeneratedProjectLauncher(ReadTextOrEmpty(path))
            || ProjectReferencesLauncher(projectDirectory))
        {
            return;
        }

        TryDeleteFile(path);
    }

    private static bool ProjectReferencesLauncher(string projectDirectory)
    {
        foreach (var target in AgentMcpConfigCatalog.All)
        {
            var path = target.ResolvePath(projectDirectory);
            if (File.Exists(path)
                && ReadTextOrEmpty(path).Contains(
                    AgentMcpConfigCatalog.ProjectLauncherFileName,
                    StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    #region Reference block

    private static string BuildReferenceBlock(
        AgentWorkspaceLink link,
        IReadOnlyList<AgentMcpConfigCatalog.Target>? targets = null)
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
        foreach (var line in AgentMcpConfigCatalog.DocTableLines(targets))
            sb.Append(line).Append('\n');
        return sb.ToString();
    }

    private static string BuildApplicationReferenceBlock(
        bool portable,
        IReadOnlyList<AgentMcpConfigCatalog.Target>? targets = null)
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
        foreach (var line in AgentMcpConfigCatalog.DocTableLines(targets))
            sb.AppendLine(line);
        return sb.ToString();
    }

    private static bool ImportsAgentsMd(string claudeMd) =>
        claudeMd.Contains("@AGENTS.md", StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Project MCP configs

    /// <summary>
    /// Merges this connection's MCP server into the project's agent configs without disturbing
    /// entries the project already had. The entry launches the portable
    /// <c>JeekRemoteManagerMcp.cmd</c> next to the project — no expanded username path, no
    /// URL. Debug pins <c>--instance</c> to this worktree; Release does not.
    /// </summary>
    private static void WriteProjectMcpConfigs(
        string projectDirectory,
        string marker,
        string serverName,
        string? connectionPath,
        string? sessionId,
        bool portable,
        IReadOnlyList<AgentMcpConfigCatalog.Target> selected)
    {
        var launch = portable
            ? WritePortableLaunch(projectDirectory, connectionPath, sessionId)
            : AgentMcpConfigCatalog.AdapterLaunch.Direct(
                AgentWorkspaceLink.AdapterPath,
                connectionPath,
                AgentWorkspaceLink.AdapterInstanceId,
                sessionId);

        foreach (var target in selected)
        {
            var path = target.ResolvePath(projectDirectory);
            if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
            {
                MergeMcpJson(
                    path,
                    target,
                    serverName,
                    AgentMcpConfigCatalog.BuildJsonEntry(target, launch));
            }
            else
            {
                UpsertTomlBlock(
                    path,
                    marker,
                    AgentMcpConfigCatalog.BuildTomlEntry(
                        target,
                        serverName,
                        launch));
            }
        }
    }

    private static void RemoveUnselectedTargets(
        string projectDirectory,
        string marker,
        string serverName,
        IReadOnlyList<AgentMcpConfigCatalog.Target> selected)
    {
        var keep = selected.ToHashSet();
        foreach (var target in AgentMcpConfigCatalog.All)
        {
            if (keep.Contains(target))
                continue;

            var path = target.ResolvePath(projectDirectory);
            if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
            {
                RemoveMcpJsonServer(path, target, serverName);
                if (target.HasOwnFolder)
                    TryDeleteEmptyFolder(path);
            }
            else
            {
                RemoveTomlBlock(path, marker);
                DeleteIfEmpty(path, removeEmptyFolder: target.HasOwnFolder);
            }
        }
    }

    private static IReadOnlyList<AgentMcpConfigCatalog.Target> ResolveTargets(
        IReadOnlyCollection<string>? selectedTargetPaths)
    {
        if (selectedTargetPaths is null)
            return AgentMcpConfigCatalog.All;

        var selected = new HashSet<string>(selectedTargetPaths, StringComparer.OrdinalIgnoreCase);
        return AgentMcpConfigCatalog.All
            .Where(target => selected.Contains(target.RelativePath))
            .ToArray();
    }

    private static bool ContainsServer(
        string projectDirectory,
        AgentMcpConfigCatalog.Target target,
        string serverName)
    {
        var path = target.ResolvePath(projectDirectory);
        if (!File.Exists(path))
            return false;

        if (target.Format == AgentMcpConfigCatalog.ConfigFormat.Json)
        {
            var root = ParseJsonObject(path);
            return root?[target.JsonRootKey!] is JsonObject servers && servers[serverName] is not null;
        }

        return ReadTextOrEmpty(path).Contains(
            $"[mcp_servers.{serverName}]",
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Writes (or refreshes) the committed <c>cmd</c> launcher. It expands
    /// <c>%LocalAppData%</c> at runtime. Debug pins the current worktree with <c>--instance</c>.
    /// </summary>
    private static AgentMcpConfigCatalog.AdapterLaunch WritePortableLaunch(
        string projectDirectory,
        string? connectionPath,
        string? sessionId = null)
    {
        var path = Path.Combine(projectDirectory, AgentMcpConfigCatalog.ProjectLauncherFileName);
        File.WriteAllText(
            path,
            AgentMcpConfigCatalog.BuildProjectLauncherScript(),
            Utf8);
        return AgentMcpConfigCatalog.AdapterLaunch.PortableProject(
            connectionPath,
            AgentWorkspaceLink.AdapterInstanceId,
            sessionId);
    }

    private static void MergeMcpJson(
        string path,
        AgentMcpConfigCatalog.Target target,
        string serverName,
        JsonObject entry)
    {
        var root = ParseJsonObject(path, throwOnMalformed: true) ?? new JsonObject();
        if (root[target.JsonRootKey!] is not JsonObject servers)
        {
            if (root[target.JsonRootKey!] is not null)
                throw new InvalidOperationException($"Existing config '{path}' has a non-object '{target.JsonRootKey}' property.");
            servers = new JsonObject();
            root[target.JsonRootKey!] = servers;
        }

        servers[serverName] = entry;
        AgentMcpConfigCatalog.ApplyJsonRootSettings(
            target,
            root,
            serverName);
        WriteJson(path, root);
    }

    private static void RemoveMcpJsonServer(
        string path,
        AgentMcpConfigCatalog.Target target,
        string serverName)
    {
        if (ParseJsonObject(path) is not { } root)
            return;
        if (root[target.JsonRootKey!] is not JsonObject servers || !servers.Remove(serverName))
            return;
        AgentMcpConfigCatalog.RemoveJsonRootSettings(target, root, serverName);

        // Nothing but the (now empty) server map left: the file only existed for this link.
        if (servers.Count == 0)
        {
            root.Remove(target.JsonRootKey!);
            if (root.Count == 0)
            {
                TryDeleteFile(path);
                return;
            }
        }

        WriteJson(path, root);
    }

    private static JsonObject? ParseJsonObject(string path, bool throwOnMalformed = false)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var text = File.ReadAllText(path);
            // Treat empty or whitespace-only placeholder files (e.g. an uninitialized
            // ~/.gemini/config/mcp_config.json) as an empty JSON object rather than corrupt JSON.
            if (string.IsNullOrWhiteSpace(text.TrimStart('\uFEFF')))
                return null;

            var node = JsonNode.Parse(
                text,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
            if (node is JsonObject obj)
                return obj;
            if (throwOnMalformed)
                throw new InvalidOperationException($"Existing config '{path}' does not contain a JSON object.");
            return null;
        }
        catch (JsonException ex)
        {
            if (throwOnMalformed)
                throw new InvalidOperationException($"Existing config '{path}' is not valid JSON: {ex.Message}", ex);
            return null;
        }
    }

    private static void WriteJson(string path, JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
            Utf8);
    }

    #endregion

    #region Marked blocks

    private static string MarkdownBegin(string relative) => $"<!-- BEGIN {BlockLabel}: {relative} -->";

    private static string MarkdownEnd(string relative) => $"<!-- END {BlockLabel}: {relative} -->";

    private static string TomlBegin(string relative) => $"# >>> {BlockLabel}: {relative} >>>";

    private static string TomlEnd(string relative) => $"# <<< {BlockLabel}: {relative} <<<";

    private static void UpsertMarkdownBlock(string path, string relative, string body)
    {
        var begin = MarkdownBegin(relative);
        var end = MarkdownEnd(relative);
        var existing = ReadTextOrEmpty(path);
        var block = begin + "\n\n" + body.TrimEnd('\r', '\n') + "\n\n" + end + "\n";

        var (start, stop) = FindBlock(existing, begin, end);
        var updated = start >= 0
            ? existing[..start] + block + existing[stop..]
            : existing.Length == 0
                ? block
                : existing.TrimEnd('\r', '\n') + "\n\n" + block;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, updated, Utf8);
    }

    private static void RemoveMarkdownBlock(string path, string relative)
    {
        if (!File.Exists(path))
            return;

        var existing = ReadTextOrEmpty(path);
        var updated = RemoveBlock(existing, MarkdownBegin(relative), MarkdownEnd(relative));
        if (!ReferenceEquals(updated, existing))
            File.WriteAllText(path, updated, Utf8);
    }

    /// <summary>
    /// Replaces the block, always re-appending it at the end of the file: a TOML table
    /// header captures every key that follows it, so our table must never sit above
    /// bare keys belonging to the project's own configuration.
    /// </summary>
    private static void UpsertTomlBlock(string path, string relative, string body)
    {
        var begin = TomlBegin(relative);
        var end = TomlEnd(relative);
        var existing = RemoveBlock(ReadTextOrEmpty(path), begin, end).TrimEnd('\r', '\n');
        var block = begin + "\n"
                    + "# Generated by JeekRemoteManager. Do not edit.\n"
                    + body.TrimEnd('\r', '\n') + "\n"
                    + end + "\n";

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, existing.Length == 0 ? block : existing + "\n\n" + block, Utf8);
    }

    private static void RemoveTomlBlock(string path, string relative)
    {
        if (!File.Exists(path))
            return;

        var existing = ReadTextOrEmpty(path);
        var updated = RemoveBlock(existing, TomlBegin(relative), TomlEnd(relative));
        if (!ReferenceEquals(updated, existing))
            File.WriteAllText(path, updated, Utf8);
    }

    /// <summary>Start index of the begin marker and the index just past the end marker (-1 when absent).</summary>
    private static (int Start, int Stop) FindBlock(string text, string begin, string end)
    {
        var start = text.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0)
            return (-1, -1);

        var endIndex = text.IndexOf(end, start, StringComparison.Ordinal);
        if (endIndex < 0)
            throw new InvalidOperationException($"Found '{begin}' without matching '{end}'. Refusing to modify the file.");
        var stop = endIndex + end.Length;

        // Swallow the single line break that terminated the block, not following blank lines.
        if (stop < text.Length && text[stop] == '\r')
            stop++;
        if (stop < text.Length && text[stop] == '\n')
            stop++;
        return (start, stop);
    }

    private static string RemoveBlock(string text, string begin, string end)
    {
        var (start, stop) = FindBlock(text, begin, end);
        if (start < 0)
            return text;

        var head = text[..start].TrimEnd('\r', '\n');
        var tail = text[stop..].TrimStart('\r', '\n');
        if (head.Length == 0)
            return tail;
        return tail.Length == 0 ? head + "\n" : head + "\n\n" + tail;
    }

    #endregion

    #region Helpers

    private static string ReadTextOrEmpty(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    /// <summary>Drops a file left blank by unlinking, and optionally its now-empty folder.</summary>
    private static void DeleteIfEmpty(string path, bool removeEmptyFolder = false)
    {
        if (!File.Exists(path) || ReadTextOrEmpty(path).Trim().Length != 0)
            return;

        TryDeleteFile(path);
        if (removeEmptyFolder)
            TryDeleteEmptyFolder(path);
    }

    /// <summary>Removes the folder holding <paramref name="path"/> once nothing is left in it.</summary>
    private static void TryDeleteEmptyFolder(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (folder is not null
                && Directory.Exists(folder)
                && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (IOException)
        {
            // Best-effort tidy-up.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort tidy-up.
        }
    }

    private static string NormalizeDirectory(string path) =>
        Path.GetFullPath(path.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void ValidateProjectDirectory(string project, string? generatedWorkspace = null)
    {
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException(project);

        if ((generatedWorkspace is not null
             && string.Equals(project, generatedWorkspace, StringComparison.OrdinalIgnoreCase))
            || IsInsideWorkspaceRoot(project))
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

    #endregion
}
