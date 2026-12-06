using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JeekTools.Update;

namespace JeekRemoteManager.Services;

public enum UpdateCheckOutcome
{
    Available,
    UpToDate,
    Failed,
}

/// <summary>
/// App-specific auto-update coordinator over <see cref="JeekTools.Update.AppUpdateClient"/>:
/// fixed CNB + GitHub <c>latest</c> channel, single-integer Git commit count version (0 = dev),
/// and self-replacement via the staged EXE's <c>--apply-update</c> mode.
/// </summary>
public static class AutoUpdateService
{
    public const string GitHubRepo = "tifish/JeekRemoteManager";
    public const string CnbRepo = "tifish-dev/JeekRemoteManager";
    public const string ReleaseTag = "latest";
    public const string ManifestFileName = "latest.json";
    public const string PackageFileName = "JeekRemoteManager-win-x64.zip";

    private static readonly string[] PreservedRootDirectories = ["config/", "connections/", "scripts/", "logs/"];

    public static string UpdateRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekRemoteManager",
        "Update");

    public static string PreferredSourceCachePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekRemoteManager",
        "update-source.json");

    public static IReadOnlyList<UpdateSource> DefaultSources { get; } = UpdateSources.ForGitHubAndCnb(
        githubRepo: GitHubRepo,
        cnbRepo: CnbRepo,
        releaseTag: ReleaseTag,
        manifestFileName: ManifestFileName,
        packageFileName: PackageFileName);

    private static readonly AppUpdateClient Client = new(new UpdateOptions
    {
        Sources = DefaultSources,
        AppExeName = "JeekRemoteManager.exe",
        StagingRoot = UpdateRoot,
        PreferredSourceCachePath = PreferredSourceCachePath,
        UserAgent = $"JeekRemoteManager/{LocalCommitCount}",
    });

    private static UpdateCheckResult? _lastCheck;
    private static string? _stagedExePath;
    private static int _stagedVersion;

    public static string DownloadUrl { get; private set; } = DefaultSources[0].PackageUrl;
    public static IReadOnlyList<string> DownloadUrls { get; } = DefaultSources.Select(s => s.PackageUrl).ToArray();
    public static int LocalCommitCount { get; } = UpdateVersion.ReadEntryAssemblyMajor();
    public static int RemoteCommitCount { get; private set; }
    public static string FailureReason { get; private set; } = "";
    public static DateTimeOffset? BuildTime { get; } = UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly());
    public static string? BuildTimeText { get; } = UpdateVersion.FormatBuildTime(BuildTime);
    public static string DisplayVersion { get; } = UpdateVersion.FormatVersionDisplay(LocalCommitCount, BuildTime);
    public static bool IsDevBuild => UpdateVersion.IsDevVersion(LocalCommitCount);
    public static string PackageDir => _stagedExePath is not null ? Path.GetDirectoryName(_stagedExePath)! : UpdateRoot;

    public static IReadOnlyList<string> GetDefaultDownloadUrls() => DownloadUrls;

    public static int GetLocalCommitCount() => LocalCommitCount;

    /// <summary>Preserves root-level user data folders while allowing bundled <c>Data/Scripts</c> to update.</summary>
    public static bool IsUpdatePayloadFile(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var prefix in PreservedRootDirectories)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    public static void CleanUp() => Client.CleanUp(AppContext.BaseDirectory);

    public static async Task<UpdateCheckOutcome> HasUpdateAsync(bool allowDevCheck = false, CancellationToken cancellationToken = default)
    {
        FailureReason = "";
        if (DebugInstanceContext.IsDebugBuild && !allowDevCheck)
            return UpdateCheckOutcome.UpToDate;

        try
        {
            var result = await Client.CheckAsync(allowDevCheck: allowDevCheck, cancellationToken).ConfigureAwait(false);
            _lastCheck = result;
            if (result is null)
            {
                RemoteCommitCount = LocalCommitCount;
                return UpdateCheckOutcome.UpToDate;
            }

            RemoteCommitCount = result.Manifest.Version;
            DownloadUrl = result.ManifestSource.PackageUrl;
            return UpdateCheckOutcome.Available;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return UpdateCheckOutcome.Failed;
        }
    }

    public static string? TryGetReusableStagedPackageDir() =>
        _stagedVersion == RemoteCommitCount && !string.IsNullOrEmpty(_stagedExePath) && File.Exists(_stagedExePath)
            ? _stagedExePath
            : null;

    public static async Task<string?> DownloadAndStageAsync(
        IReadOnlyList<string>? urls = null,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FailureReason = "";
        if (_lastCheck is not { } check)
        {
            FailureReason = "No update check result available.";
            return null;
        }

        try
        {
            if (urls is { Count: > 0 })
            {
                var customSources = urls.Select((u, i) => new UpdateSource($"Custom-{i + 1}", check.ManifestSource.ManifestUrl, u)).ToArray();
                check = check with { Sources = customSources };
            }

            var (stagedExe, winner) = await Client.DownloadAndStageAsync(check, progress, cancellationToken).ConfigureAwait(false);
            DownloadUrl = winner.PackageUrl;
            _stagedExePath = stagedExe;
            _stagedVersion = check.Manifest.Version;
            return stagedExe;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return null;
        }
    }

    public static bool LaunchInstall(string stagedExePath)
    {
        try
        {
            if (!SelfUpdateApplier.IsDirectoryWritable(AppContext.BaseDirectory))
            {
                FailureReason = $"Program directory is not writable: {AppContext.BaseDirectory}";
                return false;
            }

            Client.LaunchApplyUpdate(stagedExePath, AppContext.BaseDirectory);
            return true;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return false;
        }
    }
}
