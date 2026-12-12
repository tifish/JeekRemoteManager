using System;
using System.IO;
using Microsoft.Win32;

namespace JeekRemoteManager.Services;

/// <summary>
/// Finds the installed agent executables on Windows — CLIs (<c>claude</c>, <c>codex</c>,
/// <c>grok</c>, <c>agy</c>) and the editors and desktop apps opened on a workspace folder.
/// </summary>
public static class AgentCliLocator
{
    /// <summary>
    /// Returns the registered shell command for a URI scheme, or <c>null</c> when Windows has
    /// no handler. Desktop protocol availability must be checked explicitly: ShellExecute can
    /// be invoked for any URI, but an unregistered scheme only fails after the user clicks it.
    /// </summary>
    public static string? FindProtocolHandler(string scheme)
    {
        if (!IsWellFormedScheme(scheme))
            return null;

        var subKey = $@"{scheme}\shell\open\command";
        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{subKey}");
            if (currentUser?.GetValue(null) is string userCommand
                && !string.IsNullOrWhiteSpace(userCommand))
            {
                return userCommand;
            }

            using var classesRoot = Registry.ClassesRoot.OpenSubKey(subKey);
            return classesRoot?.GetValue(null) is string machineCommand
                   && !string.IsNullOrWhiteSpace(machineCommand)
                ? machineCommand
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether Windows routes <paramref name="scheme"/> to any handler. Packaged apps
    /// (MSIX/Store) register the scheme key with only a <c>URL Protocol</c> value — activation
    /// runs through the package manifest, so there is no <c>shell\open\command</c> and
    /// <see cref="FindProtocolHandler"/> reports nothing even when the app is installed.
    /// Codex Desktop ships that way.
    /// </summary>
    public static bool IsUriSchemeRegistered(string scheme)
    {
        if (!IsWellFormedScheme(scheme))
            return false;

        try
        {
            using var currentUser = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{scheme}");
            if (currentUser?.GetValue("URL Protocol") is not null)
                return true;

            using var classesRoot = Registry.ClassesRoot.OpenSubKey(scheme);
            return classesRoot?.GetValue("URL Protocol") is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsWellFormedScheme(string scheme) =>
        !string.IsNullOrWhiteSpace(scheme)
        && scheme.All(ch => char.IsLetterOrDigit(ch) || ch is '+' or '-' or '.');

    /// <summary>
    /// Returns the full path to <c>claude.exe</c> (or the native launcher), or <c>null</c> if
    /// it is not installed. Probes PATH plus the native installer's default location
    /// (<c>%USERPROFILE%\.local\bin</c>) and the npm global prefix.
    /// </summary>
    public static string? FindClaude()
    {
        foreach (var candidate in EnumerateClaudeCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath("claude.exe") ?? FindOnPath("claude.cmd") ?? FindOnPath("claude");
        return found is null ? null : ResolveRealPath(found);
    }

    /// <summary>
    /// Returns the full path to <c>codex.exe</c>, or <c>null</c> if it is not installed.
    /// Probes PATH plus the native installer's default location
    /// (<c>%LOCALAPPDATA%\Programs\OpenAI\Codex\bin</c>) and the npm global prefix.
    /// </summary>
    public static string? FindCodex()
    {
        foreach (var candidate in EnumerateCodexCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath("codex.exe") ?? FindOnPath("codex.cmd") ?? FindOnPath("codex");
        return found is null ? null : ResolveRealPath(found);
    }

    /// <summary>
    /// Returns the full path to <c>grok.exe</c> (Grok Build CLI), or <c>null</c> if it is not
    /// installed. Probes PATH plus the native installer's default location
    /// (<c>%USERPROFILE%\.grok\bin</c>).
    /// </summary>
    public static string? FindGrok()
    {
        foreach (var candidate in EnumerateGrokCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath("grok.exe") ?? FindOnPath("grok.cmd") ?? FindOnPath("grok");
        return found is null ? null : ResolveRealPath(found);
    }

    public static string? FindCopilot() =>
        FindNpmOrPathCommand("copilot", includeWinGetLink: true);

    public static string? FindOpenCode()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var native = Path.Combine(home, ".opencode", "bin", "opencode.exe");
        return File.Exists(native)
            ? ResolveRealPath(native)
            : FindNpmOrPathCommand("opencode");
    }

    public static string? FindPi() => FindNpmOrPathCommand("pi");

    /// <summary>
    /// Returns the full path to <c>agy.exe</c> (Antigravity CLI), or <c>null</c> if it is not
    /// installed. The installer drops it under <c>%LOCALAPPDATA%\agy\bin</c>.
    /// </summary>
    public static string? FindAntigravityCli()
    {
        foreach (var candidate in EnumerateAntigravityCliCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath("agy.exe") ?? FindOnPath("agy.cmd") ?? FindOnPath("agy");
        return found is null ? null : ResolveRealPath(found);
    }

    /// <summary>
    /// Returns the full path to <c>Antigravity.exe</c> (the Antigravity 2.0 desktop app), or
    /// <c>null</c> if it is not installed. Distinct from the IDE, which installs beside it under
    /// its own "Antigravity IDE" folder.
    /// </summary>
    public static string? FindAntigravityDesktop()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidate = Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe");
        return File.Exists(candidate) ? ResolveRealPath(candidate) : null;
    }

    /// <summary>
    /// Returns the full path to <c>Antigravity IDE.exe</c>, or <c>null</c> if it is not installed.
    /// </summary>
    public static string? FindAntigravityIde()
    {
        foreach (var candidate in EnumerateAntigravityIdeCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        return null;
    }

    /// <summary>
    /// Returns the full path to the Grok Build desktop app (Agents Window), or <c>null</c> if it
    /// is not installed. Grok Build Desktop evolved from Cursor and currently still distributes
    /// as <c>Cursor.exe</c> under per-user or Program Files install folders; future <c>Grok Build</c>
    /// install paths are probed first.
    /// </summary>
    public static string? FindGrokDesktop()
    {
        foreach (var candidate in EnumerateGrokDesktopCandidates())
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath("Grok Build.exe")
                    ?? FindOnPath("grok-build.cmd")
                    ?? FindOnPath("Cursor.exe")
                    ?? FindOnPath("cursor.cmd");
        if (found is not null)
            return ResolveRealPath(found);

        // Custom install folders still register the desktop protocol handler; only accept it
        // when the referenced executable actually exists on disk (uninstalls can leave stale keys).
        foreach (var scheme in new[] { "grok-build", "cursor" })
        {
            if (TryExtractExecutableFromProtocolHandler(scheme) is { } exe)
                return ResolveRealPath(exe);
        }

        return null;
    }

    /// <summary>
    /// Returns the <c>t3.cmd</c> launcher the T3 Code desktop app writes into its home
    /// (<c>%T3CODE_HOME%</c>, default <c>%USERPROFILE%\.t3</c>) on startup, or <c>null</c>.
    /// Only that location is probed: a bare <c>t3</c> on PATH is too generic a name to trust.
    /// </summary>
    public static string? FindT3CodeCli()
    {
        foreach (var home in EnumerateT3CodeHomes())
        {
            var candidate = Path.Combine(home, "bin", "t3.cmd");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Returns the T3 Code desktop executable, or <c>null</c> if it is not installed. The file
    /// name carries the release channel (<c>T3 Code (Alpha).exe</c>, <c>T3 Code (Beta).exe</c>),
    /// so the per-user install folder is searched; the <c>t3code:</c> handler covers the rest.
    /// </summary>
    public static string? FindT3CodeDesktop()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installDir = Path.Combine(localAppData, "Programs", "t3code");
        try
        {
            if (Directory.Exists(installDir))
            {
                foreach (var candidate in Directory.EnumerateFiles(installDir, "T3 Code*.exe"))
                    return candidate;
            }
        }
        catch
        {
            // Fall through to the protocol handler.
        }

        // The handler command is `"<exe>" "%1"`.
        return TryExtractExecutableFromProtocolHandler("t3code");
    }

    private static string? TryExtractExecutableFromProtocolHandler(string scheme)
    {
        if (FindProtocolHandler(scheme) is not { } command)
            return null;

        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end > 1 && command[1..end] is var exe && File.Exists(exe))
                return exe;
            return null;
        }

        // Unquoted command line such as `C:\Tools\Cursor\Cursor.exe %1`.
        var exeEnd = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeEnd > 0)
        {
            var candidate = command[..(exeEnd + 4)];
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateT3CodeHomes()
    {
        if (Environment.GetEnvironmentVariable("T3CODE_HOME") is { Length: > 0 } configured)
            yield return configured.Trim();

        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".t3");
    }

    /// <summary>
    /// Resolves symlinks and directory junctions so the CLI runs from its real install
    /// directory. The Codex standalone installer exposes codex.exe through a junction
    /// (%LOCALAPPDATA%\Programs\OpenAI\Codex\bin → ~\.codex\packages\standalone\current\bin),
    /// and codex.exe locates its Windows sandbox helpers in a codex-resources directory
    /// relative to its own path — launched through the junction that directory does not
    /// exist and sandboxed commands fail with "program not found".
    /// </summary>
    internal static string ResolveRealPath(string path)
    {
        try
        {
            if (new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } fileTarget)
            {
                // Keep argv[0]-dispatch shims (e.g. mise's codex.exe → mise.exe) unresolved:
                // the target binary picks its behavior from the invoked file name, so
                // launching the resolved path directly loses the tool identity.
                return string.Equals(fileTarget.Name, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)
                    ? fileTarget.FullName
                    : path;
            }

            // The file itself is not a link; resolve the nearest ancestor directory that is.
            var suffix = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(dir)
                    && new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true) is { } dirTarget)
                {
                    return Path.Combine(dirTarget.FullName, suffix);
                }

                suffix = Path.Combine(Path.GetFileName(dir), suffix);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Resolution is best-effort; fall back to the discovered path.
        }

        return path;
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateClaudeCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".local", "bin", "claude.exe");
        yield return Path.Combine(home, ".local", "bin", "claude");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(appData, "npm", "claude.cmd");
        yield return Path.Combine(appData, "npm", "claude.exe");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateCodexCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(appData, "npm", "codex.cmd");
        yield return Path.Combine(appData, "npm", "codex.exe");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateGrokDesktopCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Path.Combine(localAppData, "Programs", "Grok Build", "Grok Build.exe");
        yield return Path.Combine(programFiles, "Grok Build", "Grok Build.exe");
        yield return Path.Combine(localAppData, "Programs", "Cursor", "Cursor.exe");
        yield return Path.Combine(programFiles, "Cursor", "Cursor.exe");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateAntigravityCliCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(localAppData, "agy", "bin", "agy.exe");
        yield return Path.Combine(localAppData, "agy", "bin", "agy");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateAntigravityIdeCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Recent builds renamed the per-user folder from "Antigravity" to "Antigravity IDE" when
        // the 2.0 desktop app took the original name; keep probing both.
        yield return Path.Combine(localAppData, "Programs", "Antigravity IDE", "Antigravity IDE.exe");
        yield return Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity IDE.exe");

        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Google",
            "Antigravity",
            "Antigravity IDE.exe");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateGrokCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".grok", "bin", "grok.exe");
        yield return Path.Combine(home, ".grok", "bin", "grok");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(localAppData, "grok", "bin", "grok.exe");
    }

    internal static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
            return null;

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full;
            try
            {
                var cleanedDir = dir.Trim().Trim('"');
                if (cleanedDir.Length == 0)
                    continue;
                full = Path.Combine(cleanedDir, fileName);
            }
            catch
            {
                continue;
            }

            if (File.Exists(full))
                return full;
        }

        return null;
    }

    private static string? FindNpmOrPathCommand(string name, bool includeWinGetLink = false)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = new System.Collections.Generic.List<string>
        {
            Path.Combine(appData, "npm", name + ".cmd"),
            Path.Combine(appData, "npm", name + ".exe"),
        };
        if (includeWinGetLink)
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WinGet",
                "Links",
                name + ".exe"));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return ResolveRealPath(candidate);
        }

        var found = FindOnPath(name + ".exe")
                    ?? FindOnPath(name + ".cmd")
                    ?? FindOnPath(name);
        return found is null ? null : ResolveRealPath(found);
    }
}
