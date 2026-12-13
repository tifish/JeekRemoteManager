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
public sealed class AutoUpdateService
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

    public static int LocalCommitCount { get; } = UpdateVersion.ReadEntryAssemblyMajor();
    public int RemoteCommitCount { get; private set; }
    public string FailureReason { get; private set; } = "";
    private static DateTimeOffset? BuildTime { get; } = UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly());
    public static string? BuildTimeText { get; } = UpdateVersion.FormatBuildTime(BuildTime);

    internal static AutoUpdateService Default { get; } = new(new AppUpdateClient(new UpdateOptions
    {
        Sources = DefaultSources,
        AppExeName = "JeekRemoteManager.exe",
        StagingRoot = UpdateRoot,
        PreferredSourceCachePath = PreferredSourceCachePath,
        UserAgent = $"JeekRemoteManager/{LocalCommitCount}",
    }));

    private readonly AppUpdateClient _client;

    internal AutoUpdateService(AppUpdateClient client) => _client = client;

    private UpdateCheckResult? _lastCheck;
    private string? _stagedExePath;
    private int _stagedVersion;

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

    public void CleanUp() => _client.CleanUp(AppContext.BaseDirectory);

    public async Task<UpdateCheckOutcome> HasUpdateAsync(bool allowDevCheck = false, CancellationToken cancellationToken = default)
    {
        FailureReason = "";
        if (DebugInstanceContext.IsDebugBuild && !allowDevCheck)
            return UpdateCheckOutcome.UpToDate;

        try
        {
            var result = await _client.CheckAsync(allowDevCheck: allowDevCheck, cancellationToken).ConfigureAwait(false);
            _lastCheck = result;
            if (result is null)
            {
                RemoteCommitCount = LocalCommitCount;
                return UpdateCheckOutcome.UpToDate;
            }

            RemoteCommitCount = result.Manifest.Version;
            return UpdateCheckOutcome.Available;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return UpdateCheckOutcome.Failed;
        }
    }

    public string? TryGetReusableStagedExePath() =>
        _stagedVersion == RemoteCommitCount && !string.IsNullOrEmpty(_stagedExePath) && File.Exists(_stagedExePath)
            ? _stagedExePath
            : null;

    public async Task<string?> DownloadAndStageAsync(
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

            var (stagedExe, _) = await _client.DownloadAndStageAsync(check, progress, cancellationToken).ConfigureAwait(false);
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

    public bool LaunchInstall(string stagedExePath)
    {
        try
        {
            if (!SelfUpdateApplier.IsDirectoryWritable(AppContext.BaseDirectory))
            {
                FailureReason = $"Program directory is not writable: {AppContext.BaseDirectory}";
                return false;
            }

            _client.LaunchApplyUpdate(stagedExePath, AppContext.BaseDirectory);
            return true;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return false;
        }
    }
}
