using System;
using System.IO;

namespace JeekRemoteManager.Services;

public sealed record DebugInstanceInfo(
    bool IsDebugBuild,
    string InstanceId,
    string InstanceLabel,
    string WorkspaceRoot,
    int ProcessId,
    string McpUrl,
    string ConfigRoot,
    string RuntimeTempRoot);

/// <summary>Stable identity and per-process runtime paths for a Debug worktree.</summary>
public static class DebugInstanceContext
{
    public static bool IsDebugBuild { get; } =
#if DEBUG
        true;
#else
        false;
#endif

    public static string WorkspaceRoot { get; } = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, ".."));

    public static string InstanceId { get; } = IsDebugBuild
        ? CreateInstanceId(AppContext.BaseDirectory)
        : "release";

    public static string BranchLabel { get; }
    public static string CommitLabel { get; }
    public static string WorktreeLabel { get; }
    public static string InstanceLabel { get; }

    public static string RuntimeTempRoot { get; } = IsDebugBuild
        ? Path.Combine(Path.GetTempPath(), "JeekRemoteManager", InstanceId)
        : Path.Combine(Path.GetTempPath(), "JeekRemoteManager");

    public static string SingleInstanceMutexName => IsDebugBuild
        ? $"JeekRemoteManager.App.SingleInstance.{InstanceId}"
        : "JeekRemoteManager.App.SingleInstance";

    public static string ActivationEventName => IsDebugBuild
        ? $"JeekRemoteManager.App.Activate.{InstanceId}"
        : "JeekRemoteManager.App.Activate";

    public static string AppUserModelId => IsDebugBuild
        ? $"JeekRemoteManager.App.Debug.{InstanceId}"
        : "JeekRemoteManager.App";

    /// <summary>Named pipe for the Debug MCP surface (object graph, probes).</summary>
    public static string DebugMcpPipeName { get; } =
        McpPipeNames.Debug(IsDebugBuild ? InstanceId : null);

    /// <summary>Named pipe for the product MCP surface shipped to end users.</summary>
    public static string ProductMcpPipeName { get; } =
        McpPipeNames.Product(IsDebugBuild ? InstanceId : null);

    private static string _mcpUrl = "";
    private static string _configRoot = SettingsService.ResolveConfigRoot(JeekTools.StorageLocation.UserDirectory);

    static DebugInstanceContext()
    {
        var git = ReadGitIdentity(WorkspaceRoot);
        BranchLabel = git.Branch;
        CommitLabel = git.Commit;
        WorktreeLabel = git.Worktree;
        InstanceLabel = IsDebugBuild
            ? $"{BranchLabel}@{CommitLabel} / {WorktreeLabel}"
            : "Release";
    }

    public static DebugInstanceInfo Info => new(
        IsDebugBuild,
        InstanceId,
        InstanceLabel,
        WorkspaceRoot,
        Environment.ProcessId,
        _mcpUrl,
        _configRoot,
        RuntimeTempRoot);

    internal static void SetMcpUrl(string value) => _mcpUrl = value ?? "";
    internal static void SetConfigRoot(string value) => _configRoot = Path.GetFullPath(value);

    public static string DecorateTitle(string title) => IsDebugBuild
        ? $"{title} [Debug: {InstanceLabel}]"
        : title;

    /// <summary>Shared with the JeekRemoteManagerMcp adapter through <see cref="McpPipeNames"/> so both
    /// sides derive the same instance id from the same executable folder.</summary>
    public static string CreateInstanceId(string executableDirectory) =>
        McpPipeNames.InstanceId(executableDirectory);

    public static bool IsCurrentExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;
        var current = Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(current)
            && string.Equals(Path.GetFullPath(executablePath), Path.GetFullPath(current),
                StringComparison.OrdinalIgnoreCase);
    }

    private static (string Branch, string Commit, string Worktree) ReadGitIdentity(string root)
    {
        try
        {
            var dotGit = Path.Combine(root, ".git");
            string gitDir;
            if (Directory.Exists(dotGit))
            {
                gitDir = dotGit;
            }
            else
            {
                var marker = File.ReadAllText(dotGit).Trim();
                if (!marker.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid .git worktree marker.");
                var value = marker[7..].Trim();
                gitDir = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
            }

            var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
            var worktree = Directory.Exists(dotGit)
                ? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar))
                : Path.GetFileName(gitDir.TrimEnd(Path.DirectorySeparatorChar));

            if (head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                var reference = head[4..].Trim();
                var branch = reference.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? reference["refs/heads/".Length..]
                    : reference;
                var commonDir = gitDir;
                var refPath = Path.Combine(gitDir, reference.Replace('/', Path.DirectorySeparatorChar));
                var commonDirPath = Path.Combine(gitDir, "commondir");
                if (File.Exists(commonDirPath))
                {
                    var common = File.ReadAllText(commonDirPath).Trim();
                    commonDir = Path.GetFullPath(Path.Combine(gitDir, common));
                    if (!File.Exists(refPath))
                        refPath = Path.Combine(commonDir, reference.Replace('/', Path.DirectorySeparatorChar));
                }
                var commit = File.Exists(refPath)
                    ? File.ReadAllText(refPath).Trim()
                    : ReadPackedRef(Path.Combine(commonDir, "packed-refs"), reference) ?? "unknown";
                return (branch, ShortCommit(commit), worktree);
            }

            return ($"detached-{ShortCommit(head)}", ShortCommit(head), worktree);
        }
        catch
        {
            return ("unknown", "unknown", Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)));
        }
    }

    private static string? ReadPackedRef(string packedRefsPath, string reference)
    {
        if (!File.Exists(packedRefsPath))
            return null;

        foreach (var rawLine in File.ReadLines(packedRefsPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or '^')
                continue;
            var sep = line.IndexOf(' ');
            if (sep > 0 && string.Equals(line[(sep + 1)..].Trim(), reference, StringComparison.Ordinal))
                return line[..sep];
        }

        return null;
    }

    private static string ShortCommit(string value) => value.Length >= 7 ? value[..7] : value;
}
