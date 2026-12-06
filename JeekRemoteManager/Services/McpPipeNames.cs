using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace JeekRemoteManager.Services;

/// <summary>
/// Named-pipe naming convention shared by the app and the <c>JeekRemoteManagerMcp</c> stdio adapter.
/// Compiled into both (the adapter links this file), so the two sides can never drift.
///
/// A single unified MCP surface is served in both Debug and Release builds. Release builds use the
/// bare name; Debug builds append an instance id derived from the executable directory so parallel
/// worktree instances never answer for each other.
/// </summary>
public static class McpPipeNames
{
    public const string ProductBase = "JeekRemoteManager.Mcp";

    public const string DebugBase = ProductBase;

    /// <summary>
    /// Stable 12-hex identity of an installation, hashed from its executable directory.
    /// The adapter lives in the same folder as the app, so it derives the same value
    /// without being told which instance to talk to.
    /// </summary>
    public static string InstanceId(string executableDirectory) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Normalize(executableDirectory))))[..12].ToLowerInvariant();

    public static string Product(string? instanceId) => Compose(ProductBase, instanceId);

    public static string Debug(string? instanceId) => Compose(ProductBase, instanceId);

    /// <summary>Resolves any surface alias plus an optional instance id to the unified pipe name.</summary>
    public static string Resolve(string? surface, string? instanceId) => Compose(ProductBase, instanceId);

    private static string Compose(string baseName, string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId)
        || instanceId.Trim().Equals("release", StringComparison.OrdinalIgnoreCase)
            ? baseName
            : $"{baseName}.{instanceId.Trim()}";

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
}
