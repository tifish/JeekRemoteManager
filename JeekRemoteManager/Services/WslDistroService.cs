using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JeekRemoteManager.Models;
using Microsoft.Win32;

namespace JeekRemoteManager.Services;

public sealed record WslDistroInfo(string Name, bool IsDefault);

/// <summary>
/// Enumerates installed WSL distributions. Reads the Lxss registry key directly
/// (fast, no process spawn, and it knows the default distribution); falls back to
/// `wsl.exe --list --quiet` only when the key exists but yielded nothing — a
/// missing key means no distribution was ever registered, so spawning wsl.exe
/// would add nothing. Note wsl.exe writes UTF-16LE when its output is redirected.
/// </summary>
public static class WslDistroService
{
    private const string LxssKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    // ListDistros is hit from UI-thread binding getters (connection editor), so
    // cache the result briefly instead of spawning wsl.exe on every evaluation.
    // Keep a longer TTL for empty results so a broken/missing WSL install doesn't
    // repeatedly stall the UI thread every 5 seconds.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EmptyCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StdoutDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly object CacheLock = new();
    private static readonly string[] WslUncPrefixes = [@"\\wsl.localhost\", @"\\wsl$\"];
    private static WslDistroInfo[]? _cache;
    private static DateTime _cacheAtUtc;

    public static string WslExePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");

    public static bool IsWslInstalled => File.Exists(WslExePath);

    /// <summary>Installed distributions, the default one first. Empty when WSL is
    /// not installed or has no distributions.</summary>
    public static IReadOnlyList<WslDistroInfo> ListDistros()
    {
        lock (CacheLock)
        {
            if (_cache is not null)
            {
                var ttl = _cache.Length == 0 ? EmptyCacheTtl : CacheTtl;
                if (DateTime.UtcNow - _cacheAtUtc < ttl)
                    return _cache;
            }

            var distros = ListFromRegistry(out var lxssKeyExists);
            if (distros.Count == 0 && lxssKeyExists)
                distros = ListFromWslExe();
            _cache = distros
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _cacheAtUtc = DateTime.UtcNow;
            return _cache;
        }
    }

    /// <summary>wsl.exe arguments for opening the connection's interactive shell.</summary>
    public static List<string> BuildLaunchArguments(Connection connection)
    {
        var args = new List<string>();

        var distro = connection.WslDistro.Trim();
        if (distro.Length > 0)
        {
            args.Add("--distribution");
            args.Add(distro);
        }

        var user = connection.Username.Trim();
        if (user.Length > 0)
        {
            args.Add("--user");
            args.Add(user);
        }

        // Without --cd the shell starts in the app's own Windows directory
        // (/mnt/...); "~" is wsl.exe's spelling of the Linux user's home.
        var startDir = connection.WslStartDirectory.Trim();
        args.Add("--cd");
        args.Add(startDir.Length > 0 ? startDir : "~");

        return args;
    }

    /// <summary>UNC root of a distribution's filesystem.</summary>
    public static string UncRoot(string distro) => @"\\wsl.localhost\" + distro;

    /// <summary>
    /// Translates a Windows path to its in-distro equivalent: drive letters map to
    /// /mnt/&lt;drive&gt;, \\wsl.localhost\&lt;distro&gt; UNC paths map back to native paths.
    /// Used when files are dropped onto a WSL terminal.
    /// </summary>
    public static string ToWslPath(string windowsPath)
    {
        var path = windowsPath.Trim();
        if (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]))
            return "/mnt/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');

        foreach (var prefix in WslUncPrefixes)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = path[prefix.Length..];
            var slash = rest.IndexOf('\\');
            return slash < 0 ? "/" : rest[slash..].Replace('\\', '/');
        }

        return path.Replace('\\', '/');
    }

    private static List<WslDistroInfo> ListFromRegistry(out bool lxssKeyExists)
    {
        var result = new List<WslDistroInfo>();
        lxssKeyExists = false;
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(LxssKeyPath);
            if (lxss is null)
                return result;

            lxssKeyExists = true;

            var defaultGuid = lxss.GetValue("DefaultDistribution") as string;
            foreach (var subKeyName in lxss.GetSubKeyNames())
            {
                using var distroKey = lxss.OpenSubKey(subKeyName);
                if (distroKey?.GetValue("DistributionName") is not string name
                    || string.IsNullOrWhiteSpace(name))
                    continue;
                // A distribution mid-install/uninstall has a non-1 State.
                if (distroKey.GetValue("State") is int state && state != 1)
                    continue;
                result.Add(new WslDistroInfo(
                    name,
                    string.Equals(subKeyName, defaultGuid, StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch
        {
            // Registry layout changed or access denied — report the key as
            // present so the wsl.exe fallback still covers it.
            lxssKeyExists = true;
        }
        return result;
    }

    private static List<WslDistroInfo> ListFromWslExe()
    {
        var result = new List<WslDistroInfo>();
        if (!IsWslInstalled)
            return result;

        try
        {
            var psi = new ProcessStartInfo(WslExePath)
            {
                UseShellExecute = false,
                // Redirect ALL stdio: launched from a windowed app (no console),
                // wsl.exe stalls for ~60 seconds per invocation when stdin/stderr
                // have no valid handles.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                // wsl.exe emits UTF-16LE on a redirected pipe.
                StandardOutputEncoding = System.Text.Encoding.Unicode,
            };
            psi.ArgumentList.Add("--list");
            psi.ArgumentList.Add("--quiet");

            using var process = Process.Start(psi);
            if (process is null)
                return result;

            process.StandardInput.Close();
            // Drain both pipes asynchronously so WaitForExit's timeout actually
            // applies (a synchronous ReadToEnd would block first) and a full
            // stderr pipe can't wedge the child.
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            ObserveFaults(errorTask);
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                ObserveFaults(outputTask);
                return result;
            }

            if (process.ExitCode != 0)
            {
                ObserveFaults(outputTask);
                return result;
            }

            // Guard against a grandchild process inheriting the stdout handle and keeping
            // ReadToEndAsync open after wsl.exe itself has already exited.
            if (!outputTask.Wait(StdoutDrainTimeout))
            {
                ObserveFaults(outputTask);
                return result;
            }

            var output = outputTask.Result;

            foreach (var line in output.Split('\n'))
            {
                var name = line.Trim().Trim('\0');
                if (name.Length > 0)
                    result.Add(new WslDistroInfo(name, IsDefault: result.Count == 0));
            }
        }
        catch
        {
            // No WSL, or wsl.exe errored — treated as "no distributions".
        }
        return result;
    }

    private static void ObserveFaults(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
}
