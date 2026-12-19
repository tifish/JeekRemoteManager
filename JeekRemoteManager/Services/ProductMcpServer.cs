using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekTools.Mcp;
using JeekRemoteManager.Models;
using JeekRemoteManager.ViewModels;
using JeekRemoteManager.Views;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekRemoteManager.Services;

/// <summary>
/// The unified MCP server: JeekRemoteManager as an agent front-end served on a single
/// named pipe (see <see cref="JeekTools.Mcp.McpApplicationIdentity"/>) so configs never carry a port or token.
/// Registers both product tools (<see cref="ProductMcpContract"/>) and Native-AOT-safe
/// diagnostic/probe tools (<see cref="DebugMcpServer"/>), with reflection-based
/// ObjectGraph tools removed.
///
/// Product responses are assembled field by field, never by serializing a <see cref="Connection"/>:
/// passwords are write-only, so no encrypted blob or clear text can leak through a field
/// added to the model later.
/// </summary>
internal static partial class ProductMcpServer
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ProductMcpServer));
    private static readonly JsonSerializerOptions PrettyOptions = new() { WriteIndented = true };

    private static readonly McpHost Host = CreateHost();

    internal static McpHost SharedHost => Host;

    public static void Start()
    {
        Host.Start();
        var endpoint = Host.PipeName.Length > 0 ? $@"\\.\pipe\{Host.PipeName}" : Host.Url;
        DebugInstanceContext.SetMcpUrl(endpoint);
        if (Host.PipeName.Length > 0)
            Log.ZLogInformation($@"MCP listening on \\.\pipe\{Host.PipeName} for {DebugInstanceContext.InstanceLabel}");
    }

    public static void Stop()
    {
        Host.Stop();
        DebugInstanceContext.SetMcpUrl("");
        BackgroundForwards.Dispose();
    }

    /// <summary>Pipe currently accepting MCP sessions ("" when stopped).</summary>
    public static string PipeName => Host.PipeName;

    private static McpHost CreateHost()
    {
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "jeek-remote-manager",
            ServerTitle = "JeekRemoteManager",
            RegisterStandardTools = true,
            GetVersion = () => $"{AutoUpdateService.GetLocalCommitCount()}",
            PipeName = DebugInstanceContext.ProductMcpPipeName,
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask()
                .WaitAsync(TimeSpan.FromMinutes(5)),
            Describe = DebugMcpServer.BuildDescribeText,
            ToolListProvider = DebugMcpContract.BuildUnifiedToolList,
        });

        host.AddTool("connection_list", ConnectionListAsync);
        host.AddTool("port_forward_ensure", PortForwardEnsureAsync);
        host.AddTool("port_forward_status", args => PortForwardReadAsync(args, close: false));
        host.AddTool("port_forward_close", args => PortForwardReadAsync(args, close: true));
        host.AddTool("connection_get", ConnectionGetAsync);
        host.AddTool("connection_create", ConnectionCreateAsync);
        host.AddTool("connection_update", ConnectionUpdateAsync);
        host.AddTool("connection_move", ConnectionMoveAsync);
        host.AddTool("connection_delete", ConnectionDeleteAsync);
        host.AddTool("connection_set_password", ConnectionSetPasswordAsync);

        host.AddTool("folder_create", FolderCreateAsync);
        host.AddTool("folder_delete", FolderDeleteAsync);
        host.AddTool("folder_move", FolderMoveAsync);

        host.AddTool("connections_import", ConnectionsImportAsync);
        host.AddTool("known_hosts_list", _ => KnownHostsListAsync());
        host.AddTool("known_hosts_forget", KnownHostsForgetAsync);

        host.AddTool("script_list", _ => ScriptListAsync());
        host.AddTool("script_get", ScriptGetAsync);
        host.AddTool("script_save", ScriptSaveAsync);
        host.AddTool("script_reload", _ => ScriptReloadAsync());
        host.AddTool("script_run", ScriptRunAsync);
        host.AddTool("script_run_batch", ScriptRunBatchAsync);
        host.AddTool("public_key_install", PublicKeyInstallAsync);

        host.AddTool("session_list", _ => SessionListAsync());
        host.AddTool("session_open", (args, ct) => SessionOpenAsync(args, reuseExisting: true, ct));
        host.AddTool("session_open_new", (args, ct) => SessionOpenAsync(args, reuseExisting: false, ct));
        host.AddTool("session_close", args => SessionCommandAsync(args, close: true));
        host.AddTool("session_activate", args => SessionCommandAsync(args, close: false));
        host.AddTool("session_move", SessionMoveAsync);

        host.AddTool("terminal_status", args => InSessionAsync(args, (tools, _) => tools.GetStatusAsync()));
        host.AddTool("terminal_run", RunCommandAsync);
        host.AddTool("terminal_run_batch", RunCommandBatchAsync);
        host.AddTool("terminal_interrupt", args => InSessionAsync(args,
            (tools, _) => tools.RunTerminalActionAsync(AgentTerminalAction.ForceInterrupt)));
        host.AddTool("terminal_reconnect", args => InSessionAsync(args,
            (tools, _) => tools.RunTerminalActionAsync(AgentTerminalAction.Reconnect)));
        host.AddTool("terminal_scrollback", args => InSessionAsync(args,
            (tools, a) => tools.GetScrollbackAsync(Math.Clamp(a["lines"]?.GetValue<int>() ?? 200, 1, 5000))));
        host.AddTool("terminal_send_keys", args => InSessionAsync(args,
            (tools, a) => tools.SendKeysAsync(McpHost.RequiredString(a, "text"))));
        host.AddTool("file_upload", (args, cancellationToken) =>
            TransferAsync(args, isUpload: true, cancellationToken));
        host.AddTool("file_download", (args, cancellationToken) =>
            TransferAsync(args, isUpload: false, cancellationToken));
        host.AddTool("monitor_snapshot", args => InSessionAsync(args, (tools, _) => tools.GetMonitorSnapshotAsync()));
        DebugMcpServer.RegisterTools(host);
        return host;
    }

    private static JsonObject ToolText(string text, bool isError = false) =>
        McpHost.ToolText(text, isError);

    private static Task<T> OnUiAsync<T>(Func<T> func) => Host.OnUiAsync(func);

    private static IClassicDesktopStyleApplicationLifetime? Desktop =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    private static MainWindow MainWindow =>
        Desktop?.MainWindow as MainWindow
        ?? throw new InvalidOperationException(
            "The JeekRemoteManager window is not ready yet (it may be waiting for the master password).");

    private static MainWindowViewModel MainVm =>
        MainWindow.DataContext as MainWindowViewModel
        ?? throw new InvalidOperationException("The main window has no view model yet.");

    #region Connections

    private static async Task<JsonObject> ConnectionListAsync(JsonObject args)
    {
        var filter = args["filter"]?.GetValue<string>();
        var folder = NormalizeTreePath(args["folder"]?.GetValue<string>());
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 200, 1, 2000);

        var (root, store) = await OnUiAsync(() => (MainVm.RootPath, MainVm.Store)).ConfigureAwait(false);
        var entries = await Task.Run(() =>
        {
            var list = new List<JsonObject>();
            foreach (var file in store.AllConnectionFiles())
            {
                var path = ToTreePath(root, file);
                if (folder.Length > 0
                    && !path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Connection connection;
                try
                {
                    connection = store.Load(file);
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning($"Could not load '{file}' for connection_list: {ex.Message}");
                    continue;
                }

                if (!MatchesFilter(connection, path, filter))
                    continue;

                list.Add(DescribeConnection(connection, path, full: false));
                if (list.Count >= limit)
                    break;
            }

            return list;
        }).ConfigureAwait(false);

        var result = new JsonObject
        {
            ["count"] = entries.Count,
            ["connections"] = new JsonArray(entries.Cast<JsonNode>().ToArray()),
        };
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ConnectionGetAsync(JsonObject args)
    {
        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var described = await OnUiAsync(() =>
        {
            var (connection, treePath, _) = LoadConnection(path);
            return DescribeConnection(connection, treePath, full: true);
        }).ConfigureAwait(false);

        return ToolText(described.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ConnectionCreateAsync(JsonObject args)
    {
        var name = McpHost.RequiredString(args, "name").Trim();
        if (name.Length == 0)
            return ToolText("A connection name is required.", isError: true);

        var typeText = (args["type"]?.GetValue<string>() ?? "ssh").Trim().ToLowerInvariant();
        var type = typeText switch
        {
            "ssh" => ConnectionType.Ssh,
            "wsl" => ConnectionType.Wsl,
            "rdp" => ConnectionType.Rdp,
            "vnc" => ConnectionType.Vnc,
            _ => throw new InvalidOperationException($"Unknown connection type '{typeText}'. Use ssh, wsl, rdp, or vnc."),
        };

        var folder = NormalizeTreePath(args["folder"]?.GetValue<string>());
        var open = args["open"]?.GetValue<bool>() ?? false;

        var connection = new Connection
        {
            ConnectionId = Guid.NewGuid().ToString(),
            Type = type,
            Name = name,
            Port = Connection.DefaultPort(type),
        };

        var report = await OnUiAsync(() =>
        {
            // ApplyEditableFields may read MainVm.Store (e.g. jump_host), so it must run on the UI thread.
            ApplyEditableFields(connection, args);
            var root = MainVm.RootPath;
            var store = MainVm.Store;
            var targetFolder = ResolveInsideRoot(root, folder, allowRoot: true);
            Directory.CreateDirectory(targetFolder);

            var savedPath = store.Save(connection, targetFolder);
            MainVm.ReloadTreeFromDisk(savedPath);

            var treePath = ToTreePath(root, savedPath);
            var result = DescribeConnection(connection, treePath, full: true);
            result["created"] = true;

            if (open && IsExternalClient(connection))
                result["launch"] = LaunchExternal(connection, treePath);
            else if (open)
                result["session"] = MainWindow.OpenTerminalSession(connection, savedPath, duplicate: false, activate: true).SessionId;

            return result;
        }).ConfigureAwait(false);

        return ToolText(report.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ConnectionUpdateAsync(JsonObject args)
    {
        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var report = await OnUiAsync(() =>
        {
            var (connection, _, filePath) = LoadConnection(path);
            ApplyEditableFields(connection, args);

            // Save into the same folder; a changed name renames the file and drops the old one.
            var store = MainVm.Store;
            var folder = Path.GetDirectoryName(filePath) ?? MainVm.RootPath;
            var savedPath = store.Save(connection, folder, previousFilePath: filePath);
            MainVm.ReloadTreeFromDisk(savedPath);

            var described = DescribeConnection(connection, ToTreePath(MainVm.RootPath, savedPath), full: true);
            described["updated"] = true;
            return described;
        }).ConfigureAwait(false);

        return ToolText(report.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ConnectionMoveAsync(JsonObject args)
    {
        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var folder = NormalizeTreePath(McpHost.RequiredString(args, "folder"));

        var report = await OnUiAsync(() =>
        {
            var (connection, _, filePath) = LoadConnection(path);
            var root = MainVm.RootPath;
            var targetFolder = ResolveInsideRoot(root, folder, allowRoot: true);
            Directory.CreateDirectory(targetFolder);

            var movedPath = MainVm.Store.MoveFileInto(filePath, targetFolder);
            MainVm.ReloadTreeFromDisk(movedPath);

            var described = DescribeConnection(connection, ToTreePath(root, movedPath), full: false);
            described["moved"] = true;
            return described;
        }).ConfigureAwait(false);

        return ToolText(report.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Deletes without a confirmation so an agent is never stuck on a dialog; the store sends
    /// the file to the Recycle Bin, which is what keeps this recoverable.
    /// </summary>
    private static async Task<JsonObject> ConnectionDeleteAsync(JsonObject args)
    {
        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var treePath = await OnUiAsync(() =>
        {
            var (_, resolved, file) = LoadConnection(path);
            MainVm.Store.DeleteFile(file);
            MainVm.ReloadTreeFromDisk();
            return resolved;
        }).ConfigureAwait(false);

        return ToolText(new JsonObject
        {
            ["status"] = "deleted",
            ["connection"] = treePath,
        }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// The only fields an agent may write, shared by create and update. Credentials are not
    /// here on purpose — they go through <c>connection_set_password</c>.
    /// </summary>
    private static void ApplyEditableFields(Connection connection, JsonObject args)
    {
        if (args["name"]?.GetValue<string>() is { } name && name.Trim().Length > 0)
            connection.Name = name.Trim();
        if (args["short_name"]?.GetValue<string>() is { } shortName)
            connection.ShortName = shortName.Trim();
        if (args["host"]?.GetValue<string>() is { } host)
            connection.Host = host.Trim();
        if (args["port"] is { } portNode)
        {
            var port = portNode.GetValue<int>();
            if (port is < 1 or > 65535)
                throw new ArgumentException("port must be between 1 and 65535.");
            connection.Port = port;
        }
        if (args["username"]?.GetValue<string>() is { } username)
            connection.Username = username.Trim();
        if (args["private_key_path"]?.GetValue<string>() is { } keyPath)
            connection.PrivateKeyPath = keyPath.Trim();
        if (args["terminal_type"]?.GetValue<string>() is { } terminalType && terminalType.Trim().Length > 0)
            connection.TerminalType = terminalType.Trim();
        if (args["terminal_encoding"]?.GetValue<string>() is { } terminalEncoding && terminalEncoding.Trim().Length > 0)
            connection.TerminalEncoding = TerminalEncoding.Normalize(terminalEncoding);
        if (args["login_commands"]?.GetValue<string>() is { } loginCommands)
            connection.LoginCommands = loginCommands;
        if (args["wsl_distro"]?.GetValue<string>() is { } distro)
            connection.WslDistro = distro.Trim();
        if (args["wsl_start_directory"]?.GetValue<string>() is { } startDirectory)
            connection.WslStartDirectory = startDirectory.Trim();
        if (args["notes"]?.GetValue<string>() is { } notes)
            connection.Notes = notes;
        if (args["auto_open_monitor_panel"] is { } monitorPanel)
            connection.AutoOpenMonitorPanel = monitorPanel.GetValue<bool>();
        if (args["auto_open_file_browser_panel"] is { } fileBrowserPanel)
            connection.AutoOpenFileBrowserPanel = fileBrowserPanel.GetValue<bool>();
        if (args["auto_log_session"] is { } logSession)
            connection.AutoLogSession = logSession.GetValue<bool>();
        if (args["jump_host"]?.GetValue<string>() is { } jumpHost)
        {
            var path = jumpHost.Trim().Replace('\\', '/').Trim('/');
            var jump = path.Length == 0 ? null : MainVm.Store.TryLoadByTreePath(path)
                ?? throw new InvalidOperationException($"Jump host '{path}' is not a saved connection.");
            if (jump is { IsSsh: false })
                throw new InvalidOperationException($"Jump host '{path}' is not an SSH connection.");
            connection.JumpHostConnectionId = jump?.ConnectionId ?? "";
            SshDialer.ResolveJumpRoute(connection, MainVm.Store.TryLoadById);
        }
        if (args["port_forwards"]?.GetValue<string>() is { } portForwards)
        {
            if (SshPortForwarding.Validate(portForwards) is { } problem)
                throw new InvalidOperationException(problem);
            connection.PortForwards = portForwards;
        }
    }

    /// <summary>
    /// Write-only credential path. The default mode never accepts the secret: it selects the
    /// connection in the tree, which opens its editor, and asks the user to type it there.
    /// </summary>
    private static async Task<JsonObject> ConnectionSetPasswordAsync(JsonObject args)
    {
        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var target = (args["target"]?.GetValue<string>() ?? "password").Trim().ToLowerInvariant();
        if (target is not ("password" or "key_passphrase"))
            return ToolText($"Unknown target '{target}'. Use password or key_passphrase.", isError: true);

        var mode = (args["mode"]?.GetValue<string>() ?? "prompt").Trim().ToLowerInvariant();
        if (mode == "prompt")
        {
            var prompted = await OnUiAsync(() =>
            {
                var (_, treePath, filePath) = LoadConnection(path);
                MainVm.SelectNodeByPath(filePath);
                MainWindow.ActivateMainWindow();
                return treePath;
            }).ConfigureAwait(false);

            return ToolText(new JsonObject
            {
                ["status"] = "awaiting_user",
                ["connection"] = prompted,
                ["message"] = $"Opened '{prompted}' in the JeekRemoteManager window. Ask the user to type the "
                              + $"{(target == "password" ? "password" : "key passphrase")} there and save; "
                              + "the secret is never passed through this channel.",
            }.ToJsonString(PrettyOptions));
        }

        if (mode != "value")
            return ToolText($"Unknown mode '{mode}'. Use prompt or value.", isError: true);

        if (args["value"]?.GetValue<string>() is not { } value)
            return ToolText("mode 'value' requires the 'value' argument.", isError: true);

        var saved = await OnUiAsync(() =>
        {
            var (connection, treePath, filePath) = LoadConnection(path);
            var encrypted = PasswordProtector.Encrypt(value);
            if (target == "password")
                connection.EncryptedPassword = encrypted;
            else
                connection.EncryptedPrivateKeyPassphrase = encrypted;

            MainVm.Store.SaveInPlace(connection, filePath);
            MainVm.ReloadTreeFromDisk(filePath);
            return treePath;
        }).ConfigureAwait(false);

        // Deliberately echoes nothing about the value, not even its length.
        return ToolText(new JsonObject
        {
            ["status"] = "saved",
            ["connection"] = saved,
            ["target"] = target,
        }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Explicit whitelist — the only place connection fields reach an agent. Credentials are
    /// reported as booleans; neither the clear text nor the encrypted blob is ever included.
    /// </summary>
    private static JsonObject DescribeConnection(Connection connection, string treePath, bool full)
    {
        var described = new JsonObject
        {
            ["connection"] = treePath,
            ["name"] = connection.Name,
            ["shortName"] = connection.ShortName,
            ["type"] = connection.Type.ToString().ToUpperInvariant(),
            ["target"] = connection.TargetLabel,
        };

        if (!full)
            return described;

        described["host"] = connection.Host;
        described["port"] = connection.Port;
        described["username"] = connection.Username;
        described["hasPassword"] = !string.IsNullOrEmpty(connection.EncryptedPassword);
        described["hasKeyPassphrase"] = !string.IsNullOrEmpty(connection.EncryptedPrivateKeyPassphrase);
        described["privateKeyPath"] = connection.PrivateKeyPath;
        described["terminalType"] = connection.TerminalType;
        described["terminalEncoding"] = TerminalEncoding.Normalize(connection.TerminalEncoding);
        described["loginCommands"] = connection.LoginCommands;
        described["usesSharedBastionTemplate"] = connection.UsesBastionProfile;
        described["autoOpenMonitorPanel"] = connection.AutoOpenMonitorPanel;
        described["autoOpenFileBrowserPanel"] = connection.AutoOpenFileBrowserPanel;
        described["autoLogSession"] = connection.AutoLogSession;
        described["jumpHost"] = MainVm.Store.TryGetTreePathById(connection.JumpHostConnectionId) ?? "";
        described["jumpHostConnectionId"] = connection.JumpHostConnectionId;
        described["portForwards"] = connection.PortForwards;
        described["wslDistro"] = connection.WslDistro;
        described["wslStartDirectory"] = connection.WslStartDirectory;
        described["notes"] = connection.Notes;
        return described;
    }

    private static bool MatchesFilter(Connection connection, string treePath, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        return treePath.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || connection.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || connection.Host.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || connection.Username.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves a tree path such as <c>vps/bwg</c> to its file and loaded model.</summary>
    internal static (Connection Connection, string TreePath, string FilePath) LoadConnection(string treePath)
    {
        var root = MainVm.RootPath;
        var store = MainVm.Store;
        var filePath = ResolveInsideRoot(root, treePath + ConnectionStore.FileExtension, allowRoot: false);

        if (!File.Exists(filePath))
        {
            // Only fall back to a bare-name match when the caller did not name a folder;
            // an explicit path like "staging/db" must never silently resolve to "prod/db".
            if (treePath.Contains('/'))
                throw new InvalidOperationException($"No connection at '{treePath}'. Use connection_list to see the tree.");

            var matches = store.AllConnectionFiles()
                .Where(f => string.Equals(
                    Path.GetFileNameWithoutExtension(f), treePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
                throw new InvalidOperationException($"No connection at '{treePath}'. Use connection_list to see the tree.");
            if (matches.Count > 1)
            {
                throw new InvalidOperationException(
                    $"'{treePath}' matches {matches.Count} connections; use the full tree path from connection_list.");
            }

            filePath = matches[0];
        }

        return (store.Load(filePath), ToTreePath(root, filePath), filePath);
    }

    private static string ResolveInsideRoot(string root, string normalizedRelative, bool allowRoot)
    {
        var fullRoot = Path.GetFullPath(root);
        if (normalizedRelative.Length == 0)
        {
            if (!allowRoot)
                throw new InvalidOperationException("Path must stay below the connection tree root.");
            return fullRoot;
        }

        if (Path.IsPathRooted(normalizedRelative))
            throw new InvalidOperationException($"Path '{normalizedRelative}' must be relative to the connection tree root.");

        var full = Path.GetFullPath(Path.Combine(fullRoot, normalizedRelative.Replace('/', Path.DirectorySeparatorChar)));
        if (!ConnectionStore.IsSameOrInside(fullRoot, full))
            throw new InvalidOperationException($"Path '{normalizedRelative}' escapes the connection tree root.");
        if (!allowRoot && string.Equals(
                full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Path must stay below the connection tree root.");
        }

        return full;
    }

    private static string ToTreePath(string root, string filePath)
    {
        var relative = Path.GetRelativePath(root, filePath);
        if (relative.EndsWith(ConnectionStore.FileExtension, StringComparison.OrdinalIgnoreCase))
            relative = relative[..^ConnectionStore.FileExtension.Length];
        return relative.Replace('\\', '/');
    }

    private static string NormalizeTreePath(string? value) =>
        (value ?? "").Trim().Replace('\\', '/').Trim('/');

    #endregion

    #region Folders

    private static async Task<JsonObject> FolderCreateAsync(JsonObject args)
    {
        var folder = NormalizeTreePath(McpHost.RequiredString(args, "folder"));
        if (folder.Length == 0)
            return ToolText("'folder' must name a folder below the tree root.", isError: true);

        var created = await OnUiAsync(() =>
        {
            var root = MainVm.RootPath;
            var path = ResolveInsideRoot(root, folder, allowRoot: false);
            Directory.CreateDirectory(path);
            MainVm.ReloadTreeFromDisk(path);
            return ToTreePath(root, path);
        }).ConfigureAwait(false);

        return ToolText(new JsonObject { ["status"] = "created", ["folder"] = created }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Deletes a folder and everything under it without a confirmation, like deleting a
    /// connection; the whole folder goes to the Recycle Bin.
    /// </summary>
    private static async Task<JsonObject> FolderDeleteAsync(JsonObject args)
    {
        var folder = NormalizeTreePath(McpHost.RequiredString(args, "folder"));
        if (folder.Length == 0)
            return ToolText("Refusing to delete the tree root.", isError: true);

        var deleted = await OnUiAsync(() =>
        {
            var root = MainVm.RootPath;
            var full = ResolveInsideRoot(root, folder, allowRoot: false);
            if (!Directory.Exists(full))
                throw new InvalidOperationException($"No folder at '{folder}'.");
            MainVm.Store.DeleteFolder(full);
            MainVm.ReloadTreeFromDisk();
            return ToTreePath(root, full);
        }).ConfigureAwait(false);

        return ToolText(new JsonObject { ["status"] = "deleted", ["folder"] = deleted }.ToJsonString(PrettyOptions));
    }

    /// <summary>Moves a folder under another parent, or renames it in place.</summary>
    private static async Task<JsonObject> FolderMoveAsync(JsonObject args)
    {
        var folder = NormalizeTreePath(McpHost.RequiredString(args, "folder"));
        if (folder.Length == 0)
            return ToolText("Refusing to move the tree root.", isError: true);

        var parent = args["parent"]?.GetValue<string>() is { } value ? NormalizeTreePath(value) : null;
        var newName = args["name"]?.GetValue<string>()?.Trim();
        if (parent is null && string.IsNullOrEmpty(newName))
            return ToolText("Pass 'parent' to move the folder, 'name' to rename it, or both.", isError: true);

        var moved = await OnUiAsync(() =>
        {
            var root = MainVm.RootPath;
            var store = MainVm.Store;
            var path = ResolveInsideRoot(root, folder, allowRoot: false);
            if (!Directory.Exists(path))
                throw new InvalidOperationException($"No folder at '{folder}'.");

            if (parent is not null)
            {
                var targetParent = ResolveInsideRoot(root, parent, allowRoot: true);
                if (ConnectionStore.IsSameOrInside(path, targetParent))
                    throw new InvalidOperationException("A folder cannot be moved inside itself.");

                Directory.CreateDirectory(targetParent);
                path = store.MoveFolderInto(path, targetParent);
            }

            if (!string.IsNullOrEmpty(newName))
                path = store.RenameFolder(path, newName);

            MainVm.ReloadTreeFromDisk(path);
            return ToTreePath(root, path);
        }).ConfigureAwait(false);

        return ToolText(new JsonObject { ["status"] = "moved", ["folder"] = moved }.ToJsonString(PrettyOptions));
    }

    #endregion

    #region Import and host keys

    /// <summary>
    /// Bulk-imports connections from another SSH client. Existing connections are left alone;
    /// the importer skips duplicates rather than overwriting them.
    /// </summary>
    private static async Task<JsonObject> ConnectionsImportAsync(JsonObject args)
    {
        var source = McpHost.RequiredString(args, "source").Trim().ToLowerInvariant();
        var path = McpHost.RequiredString(args, "path").Trim();
        if (!Directory.Exists(path))
            return ToolText($"No folder at '{path}'.", isError: true);

        if (source is not ("xshell" or "securecrt" or "finalshell"))
            throw new InvalidOperationException($"Unknown source '{source}'. Use xshell, securecrt, or finalshell.");

        var store = await OnUiAsync(() => MainVm.Store).ConfigureAwait(false);
        var report = await Task.Run(() =>
        {
            var result = new JsonObject { ["source"] = source, ["path"] = path };
            switch (source)
            {
                case "xshell":
                    {
                        var imported = new XshellImporter(store).Import(path);
                        result["imported"] = imported.Imported;
                        result["skipped"] = imported.Skipped;
                        result["folders"] = imported.Folders;
                        result["passwordsImported"] = imported.PasswordsImported;
                        break;
                    }

                case "securecrt":
                    {
                        var imported = new SecureCrtImporter(store).Import(path);
                        result["imported"] = imported.Imported;
                        result["skipped"] = imported.Skipped;
                        result["folders"] = imported.Folders;
                        result["passwordsImported"] = imported.PasswordsImported;
                        break;
                    }

                case "finalshell":
                    {
                        var imported = new FinalShellImporter(store).Import(path);
                        result["imported"] = imported.Imported;
                        result["skipped"] = imported.Skipped;
                        result["folders"] = imported.Folders;
                        // FinalShell passwords cannot be decrypted; the user fills them in later.
                        result["passwordsImported"] = 0;
                        break;
                    }
            }

            return result;
        }).ConfigureAwait(false);

        await OnUiAsync(() =>
        {
            MainVm.ReloadTreeFromDisk();
            return true;
        }).ConfigureAwait(false);

        return ToolText(report.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> KnownHostsListAsync()
    {
        var hosts = await Task.Run(() => KnownHostsStore.Default.All()
            .OrderBy(entry => entry.Host, StringComparer.OrdinalIgnoreCase)
            .Select(JsonNode (entry) => new JsonObject
            {
                ["host"] = entry.Host,
                ["fingerprint"] = entry.Fingerprint,
                ["keyType"] = entry.KeyType,
            })
            .ToArray()).ConfigureAwait(false);

        return ToolText(new JsonObject
        {
            ["count"] = hosts.Length,
            ["hosts"] = new JsonArray(hosts),
        }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Drops a stored host fingerprint, the equivalent of <c>ssh-keygen -R</c> — what you need
    /// after a server is rebuilt and its key legitimately changed.
    /// </summary>
    private static async Task<JsonObject> KnownHostsForgetAsync(JsonObject args)
    {
        var host = McpHost.RequiredString(args, "host").Trim();
        var port = args["port"]?.GetValue<int>() ?? 22;

        var forgotten = await Task.Run(() => KnownHostsStore.Default.Forget(host, port)).ConfigureAwait(false);
        return ToolText(new JsonObject
        {
            ["status"] = forgotten ? "forgotten" : "not_stored",
            ["host"] = $"{host}:{port}",
        }.ToJsonString(PrettyOptions));
    }

    #endregion

    #region Scripts

    private static async Task<JsonObject> ScriptListAsync()
    {
        var snapshot = await OnUiAsync(() => (
            UserRoot: MainVm.ScriptsRootPath,
            Suites: MainVm.ScriptSuites
                .Select(suite => BuildScriptSuiteJson(suite, includeContents: false))
                .ToList())).ConfigureAwait(false);

        var result = new JsonObject
        {
            ["userRoot"] = snapshot.UserRoot,
            ["count"] = snapshot.Suites.Count,
            ["suites"] = new JsonArray(snapshot.Suites.Cast<JsonNode>().ToArray()),
        };
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ScriptGetAsync(JsonObject args)
    {
        var suiteName = McpHost.RequiredString(args, "suite");
        var suite = await OnUiAsync(() =>
            MainVm.ScriptSuites.FirstOrDefault(s =>
                string.Equals(s.Name, suiteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"No script suite '{suiteName}'. Call script_list.")).ConfigureAwait(false);

        var result = await Task.Run(() => BuildScriptSuiteJson(suite, includeContents: true)).ConfigureAwait(false);
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ScriptSaveAsync(JsonObject args)
    {
        var suiteName = McpHost.RequiredString(args, "suite");
        var parameters = ParseScriptParameters(args);
        var scripts = ParseScriptContents(args);

        var saved = await OnUiAsync(() =>
        {
            var existing = MainVm.ScriptSuites.FirstOrDefault(s =>
                string.Equals(s.Name, suiteName, StringComparison.OrdinalIgnoreCase));
            if (existing?.Source == RemoteScriptSuiteSource.BuiltIn)
            {
                throw new InvalidOperationException(
                    $"'{suiteName}' is a built-in suite. Save it under a new user suite name.");
            }

            var store = new RemoteScriptStore(MainVm.ScriptsRootPath);
            var result = store.SaveSuite(suiteName, parameters, scripts);
            MainVm.ReloadScriptsFromDisk();
            return result;
        }).ConfigureAwait(false);

        var resultJson = BuildScriptSuiteJson(saved.Suite, includeContents: false);
        resultJson["status"] = saved.Created ? "created" : "updated";
        return ToolText(resultJson.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ScriptReloadAsync()
    {
        await OnUiAsync(() =>
        {
            MainVm.ReloadScriptsFromDisk();
            return true;
        }).ConfigureAwait(false);
        return await ScriptListAsync().ConfigureAwait(false);
    }

    private static JsonObject BuildScriptSuiteJson(
        RemoteScriptSuite suite,
        bool includeContents)
    {
        var scripts = suite.Scripts
            .Select(JsonNode (script) =>
            {
                var result = new JsonObject
                {
                    ["script"] = script.Name,
                    ["title"] = script.DisplayName,
                    ["path"] = script.FullPath,
                };
                if (includeContents)
                    result["content"] = File.ReadAllText(script.FullPath);
                return result;
            })
            .ToArray();

        return new JsonObject
        {
            ["suite"] = suite.Name,
            ["source"] = suite.Source.ToString(),
            ["directory"] = suite.FullPath,
            ["parameterFile"] = Path.Combine(suite.FullPath, RemoteScriptStore.ParameterFileName),
            ["scripts"] = new JsonArray(scripts),
            // Parameter shapes only. Secret defaults remain write-only.
            ["parameters"] = new JsonArray(suite.Parameters
                .Select(JsonNode (parameter) => new JsonObject
                {
                    ["name"] = parameter.Name,
                    ["type"] = parameter.Type.ToString(),
                    ["default"] = parameter.Type == RemoteScriptParameterType.Secret
                        ? ""
                        : parameter.DefaultValue,
                    ["options"] = new JsonArray(parameter.EnumOptions.Select(JsonNode (o) => o).ToArray()),
                })
                .ToArray()),
            ["errors"] = new JsonArray(suite.Errors.Select(JsonNode (e) => e).ToArray()),
        };
    }

    private static IReadOnlyList<RemoteScriptParameter>? ParseScriptParameters(JsonObject args)
    {
        if (!args.TryGetPropertyValue("parameters", out var node))
            return null;
        if (node is not JsonArray array)
            throw new InvalidOperationException("'parameters' must be an array.");

        var result = new List<RemoteScriptParameter>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject parameter)
                throw new InvalidOperationException("Every parameter must be an object.");

            var name = McpHost.RequiredString(parameter, "name");
            var rawType = McpHost.RequiredString(parameter, "type");
            var type = rawType.Trim().ToLowerInvariant() switch
            {
                "string" => RemoteScriptParameterType.String,
                "number" => RemoteScriptParameterType.Number,
                "bool" => RemoteScriptParameterType.Bool,
                "secret" => RemoteScriptParameterType.Secret,
                "enum" => RemoteScriptParameterType.Enum,
                _ => throw new InvalidOperationException(
                    $"Unknown script parameter type '{rawType}'."),
            };

            var options = (parameter["options"] as JsonArray)?
                .Select(value => value?.GetValue<string>() ?? "")
                .ToList() ?? [];
            result.Add(new RemoteScriptParameter
            {
                Name = name,
                Type = type,
                DefaultValue = parameter["default"]?.GetValue<string>() ?? "",
                EnumOptions = options,
            });
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string>? ParseScriptContents(JsonObject args)
    {
        if (!args.TryGetPropertyValue("scripts", out var node))
            return null;
        if (node is not JsonArray array)
            throw new InvalidOperationException("'scripts' must be an array.");

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array)
        {
            if (item is not JsonObject script)
                throw new InvalidOperationException("Every script must be an object.");

            var name = McpHost.RequiredString(script, "name");
            var content = McpHost.RequiredString(script, "content");
            if (!result.TryAdd(name, content))
                throw new InvalidOperationException($"Duplicate script file '{name}'.");
        }

        return result;
    }

    /// <summary>
    /// Runs one script of a suite on an open session. Parameter values come from the
    /// connection's saved binding, with anything passed in <c>params</c> layered on top for
    /// this run only — including secrets, which are accepted but never read back.
    /// </summary>
    private static async Task<JsonObject> ScriptRunAsync(
        JsonObject args,
        CancellationToken cancellationToken)
    {
        var suiteName = McpHost.RequiredString(args, "suite");
        var scriptName = McpHost.RequiredString(args, "script");
        var overrides = args["params"] as JsonObject;

        // Resolve the script before the session: a wrong suite name should be reported as
        // such, not masked by "no session is open".
        var (suite, scriptFile) = await ResolveScriptAsync(suiteName, scriptName).ConfigureAwait(false);

        var view = await ResolveSessionViewAsync(args).ConfigureAwait(false);
        var binding = await OnUiAsync(() => BuildScriptBinding(suite, view.Connection, overrides))
            .ConfigureAwait(false);

        if (await OnUiAsync(() => view.IsScriptRunning).ConfigureAwait(false))
            return ToolText("This session is already running a script; wait for it to finish.", isError: true);

        var result = await view.RunScriptAsync(suite, scriptFile, binding, cancellationToken)
            .ConfigureAwait(false);

        // The run streams into the session's terminal; hand back the tail so the agent can
        // read what happened without a second round trip.
        var tail = await view.AgentRemoteTools.GetScrollbackAsync(200, cancellationToken).ConfigureAwait(false);
        return ToolText(new JsonObject
        {
            ["suite"] = suite.Name,
            ["script"] = scriptFile.Name,
            ["exitCode"] = result.ExitCode,
            ["seconds"] = Math.Round((result.FinishedAt - result.StartedAt).TotalSeconds, 1),
            ["terminalTail"] = tail,
        }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Runs one script across several connections — the "apply this to all of them" case.
    /// Sessions are opened as needed, each connection keeps its own saved parameter binding,
    /// and one failure does not stop the rest.
    /// </summary>
    private static async Task<JsonObject> ScriptRunBatchAsync(
        JsonObject args,
        CancellationToken cancellationToken)
    {
        var suiteName = McpHost.RequiredString(args, "suite");
        var scriptName = McpHost.RequiredString(args, "script");
        var overrides = args["params"] as JsonObject;
        var openMissing = args["open_missing"]?.GetValue<bool>() ?? true;
        var sequential = args["sequential"]?.GetValue<bool>() ?? false;

        var connections = (args["connections"] as JsonArray)?
            .Select(node => NormalizeTreePath(node?.GetValue<string>()))
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (connections.Count == 0)
            return ToolText("'connections' must list at least one connection tree path.", isError: true);

        var (suite, scriptFile) = await ResolveScriptAsync(suiteName, scriptName).ConfigureAwait(false);

        async Task<JsonObject> RunOneAsync(string path)
        {
            var entry = new JsonObject { ["connection"] = path };
            try
            {
                var view = await ResolveOrOpenSessionAsync(path, openMissing).ConfigureAwait(false);
                var binding = await OnUiAsync(() => BuildScriptBinding(suite, view.Connection, overrides))
                    .ConfigureAwait(false);
                var result = await view.RunScriptAsync(suite, scriptFile, binding, cancellationToken)
                    .ConfigureAwait(false);

                entry["status"] = result.ExitCode == 0 ? "ok" : "failed";
                entry["exitCode"] = result.ExitCode;
                entry["seconds"] = Math.Round((result.FinishedAt - result.StartedAt).TotalSeconds, 1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                entry["status"] = "error";
                entry["error"] = ex.Message;
            }

            return entry;
        }

        var results = new List<JsonObject>(connections.Count);
        if (sequential)
        {
            foreach (var path in connections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await RunOneAsync(path).ConfigureAwait(false));
            }
        }
        else
        {
            // Each session owns its own shell and script lock, so the default is all at once.
            results.AddRange(await Task.WhenAll(connections.Select(RunOneAsync)).ConfigureAwait(false));
        }

        return ToolText(new JsonObject
        {
            ["suite"] = suite.Name,
            ["script"] = scriptFile.Name,
            ["succeeded"] = results.Count(r => r["status"]?.GetValue<string>() == "ok"),
            ["total"] = results.Count,
            ["results"] = new JsonArray(results.Cast<JsonNode>().ToArray()),
        }.ToJsonString(PrettyOptions));
    }

    private static Task<(RemoteScriptSuite Suite, RemoteScriptFile Script)> ResolveScriptAsync(
        string suiteName,
        string scriptName) =>
        OnUiAsync(() =>
        {
            var found = MainVm.ScriptSuites.FirstOrDefault(s =>
                            string.Equals(s.Name, suiteName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(
                            $"No script suite '{suiteName}'. Call script_list.");

            var file = found.Scripts.FirstOrDefault(s =>
                           string.Equals(s.Name, scriptName, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(s.DisplayName, scriptName, StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidOperationException(
                           $"Suite '{found.Name}' has no script '{scriptName}'. Call script_list.");

            return (found, file);
        });

    /// <summary>RDP and VNC open in mstsc / TigerVNC rather than in a terminal tab.</summary>
    private static bool IsExternalClient(Connection connection) =>
        connection.Type is ConnectionType.Rdp or ConnectionType.Vnc;

    /// <summary>
    /// Starts the external client without waiting for it. A missing VNC viewer is offered for
    /// installation in the window, so that case reports awaiting_user instead of blocking.
    /// </summary>
    private static JsonObject LaunchExternal(Connection connection, string treePath)
    {
        var needsUser = connection.IsVnc && VncViewer.Locate() is null;
        _ = MainVm.LaunchExternalReportingErrorsAsync(connection);
        if (needsUser)
            MainWindow.ActivateMainWindow();

        return new JsonObject
        {
            ["status"] = needsUser ? "awaiting_user" : "launched",
            ["connection"] = treePath,
            ["message"] = needsUser
                ? "The TigerVNC viewer is not installed; the JeekRemoteManager window asks the user whether to "
                  + "install it with winget, then opens the connection. There is no terminal session."
                : $"Opened in the external {connection.Type.ToDisplayName()} client. There is no terminal session.",
        };
    }

    /// <summary>Existing session for a connection, opening one when allowed.</summary>
    private static async Task<TerminalView> ResolveOrOpenSessionAsync(string connectionPath, bool openMissing)
    {
        var existing = await OnUiAsync(() => MainWindow.EnumerateTerminalSessions()
            .FirstOrDefault(s => string.Equals(s.SessionId, connectionPath, StringComparison.OrdinalIgnoreCase)
                                 || s.SessionId.StartsWith(connectionPath + " (", StringComparison.OrdinalIgnoreCase))
            .View).ConfigureAwait(false);
        if (existing is not null)
            return existing;

        if (!openMissing)
            throw new InvalidOperationException($"'{connectionPath}' has no open session.");

        return await OnUiAsync(() =>
        {
            var (connection, _, filePath) = LoadConnection(connectionPath);
            if (IsExternalClient(connection))
            {
                throw new InvalidOperationException(
                    $"'{connectionPath}' is an {connection.Type.ToDisplayName()} connection; it opens in an external viewer and has no terminal session.");
            }

            return MainWindow.OpenTerminalSession(connection, filePath, duplicate: false, activate: false).View;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Installs a local public key into the session's remote account. Idempotent: an
    /// already-present key is reported, not duplicated.
    /// </summary>
    private static async Task<JsonObject> PublicKeyInstallAsync(
        JsonObject args,
        CancellationToken cancellationToken)
    {
        var keyPath = args["public_key_path"]?.GetValue<string>();
        var keyText = args["public_key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(keyText))
        {
            if (string.IsNullOrWhiteSpace(keyPath))
                return ToolText("Pass either 'public_key' or 'public_key_path'.", isError: true);
            if (!File.Exists(keyPath))
                return ToolText($"No public key file at '{keyPath}'.", isError: true);
            keyText = await File.ReadAllTextAsync(keyPath, cancellationToken).ConfigureAwait(false);
        }

        var view = await ResolveSessionViewAsync(args).ConfigureAwait(false);
        var result = await view.InstallPublicKeyAsync(keyText, cancellationToken).ConfigureAwait(false);
        return ToolText(new JsonObject
        {
            ["status"] = result.AlreadyPresent ? "already_present" : "installed",
            ["output"] = result.Output,
        }.ToJsonString(PrettyOptions));
    }

    /// <summary>
    /// Saved binding for this suite (secrets decrypted for the run) with the caller's
    /// overrides layered on top. Nothing is written back to the connection.
    /// </summary>
    private static ConnectionScriptBinding BuildScriptBinding(
        RemoteScriptSuite suite,
        Connection? connection,
        JsonObject? overrides)
    {
        var saved = connection?.ScriptBindings.FirstOrDefault(b => string.Equals(
            RemoteScriptSuiteNames.NormalizeBindingName(b.Name),
            RemoteScriptSuiteNames.NormalizeBindingName(suite.Name),
            StringComparison.OrdinalIgnoreCase));

        var binding = saved is null
            ? new ConnectionScriptBinding { Name = suite.Name }
            : RemoteScriptLauncher.UnprotectSecretValues(suite, RemoteScriptLauncher.CloneBinding(saved));

        if (overrides is null)
            return binding;

        foreach (var (name, value) in overrides)
        {
            var text = value?.ToString() ?? "";
            if (binding.Params.FirstOrDefault(p =>
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                existing.Value = text;
            }
            else
            {
                binding.Params.Add(new ConnectionScriptParameterValue { Name = name, Value = text });
            }
        }

        return binding;
    }

    #endregion

    #region Sessions

    private static async Task<JsonObject> SessionListAsync()
    {
        var sessions = await OnUiAsync(() => MainWindow.EnumerateTerminalSessions()
            .Select(s => new JsonObject
            {
                ["session"] = s.SessionId,
                ["name"] = s.View.Connection?.Name ?? s.SessionId,
                ["type"] = (s.View.Connection?.Type ?? ConnectionType.Ssh).ToString().ToUpperInvariant(),
                ["target"] = s.View.Connection?.TargetLabel ?? "",
                ["live"] = s.View.IsSessionLive,
                ["active"] = ReferenceEquals(s.Tab, MainWindow.SelectedTerminalTab),
            })
            .ToList()).ConfigureAwait(false);

        var result = new JsonObject
        {
            ["count"] = sessions.Count,
            ["sessions"] = new JsonArray(sessions.Cast<JsonNode>().ToArray()),
        };
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> SessionOpenAsync(
        JsonObject args,
        bool reuseExisting,
        CancellationToken cancellationToken)
    {
        if (args["duplicate"]?.GetValue<bool>() == true)
            return ToolText("Use session_open_new to open a new tab.", isError: true);

        var path = NormalizeTreePath(McpHost.RequiredString(args, "connection"));
        var activate = args["activate"]?.GetValue<bool>() ?? true;
        var waitSeconds = Math.Clamp(args["wait_seconds"]?.GetValue<int>() ?? 30, 1, 300);

        var (sessionId, external, connected) = await OnUiAsync(() =>
        {
            var (connection, treePath, filePath) = LoadConnection(path);
            if (IsExternalClient(connection))
                return ("", LaunchExternal(connection, treePath), Task.CompletedTask);

            var (id, view, _) = MainWindow.OpenTerminalSession(connection, filePath,
                duplicate: !reuseExisting, activate: activate, reuseExisting: reuseExisting);
            return (id, (JsonObject?)null, view.WaitUntilConnectedAsync());
        }).ConfigureAwait(false);
        if (external is not null)
            return ToolText(external.ToJsonString(PrettyOptions));

        // Logging in can need the user (master password, two-factor, a bastion menu). Wait a
        // bounded time for the shell, then hand back a pollable id instead of holding the
        // tool call open. A failed connection answers at once rather than at the deadline.
        string status;
        string message;
        try
        {
            await connected.WaitAsync(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
            status = "open";
            message = "The shell is up; address it with this session id.";
        }
        catch (TimeoutException)
        {
            status = "awaiting_user";
            message = "Still logging in — the JeekRemoteManager window may be waiting for the user "
                      + "(master password, two-factor, bastion menu). Poll session_list for 'live'.";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            status = "failed";
            message = "The session was closed or restarted before its shell came up.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            status = "failed";
            message = ex.Message;
        }

        return ToolText(new JsonObject
        {
            ["status"] = status,
            ["session"] = sessionId,
            ["message"] = message,
        }.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> SessionCommandAsync(JsonObject args, bool close)
    {
        var id = McpHost.RequiredString(args, "session");
        var report = await OnUiAsync(() =>
        {
            if (MainWindow.EnumerateTerminalSessions().FirstOrDefault(s =>
                    string.Equals(s.SessionId, id, StringComparison.OrdinalIgnoreCase)) is not { View: not null } session)
                throw new InvalidOperationException($"No open session '{id}'. Call session_list.");

            if (close)
            {
                MainWindow.CloseTerminalSession(session.Tab);
                return $"Closed session '{session.SessionId}'.";
            }

            MainWindow.ActivateTerminalSession(session.Tab, session.View);
            return $"Brought session '{session.SessionId}' to the front.";
        }).ConfigureAwait(false);

        return ToolText(report);
    }

    private static async Task<JsonObject> SessionMoveAsync(JsonObject args)
    {
        var id = McpHost.RequiredString(args, "session");
        var position = args["position"]?.GetValue<int>()
                       ?? throw new InvalidOperationException("'position' is required.");

        var result = await OnUiAsync(() =>
        {
            var sessions = MainWindow.EnumerateTerminalSessions();
            if (sessions.FirstOrDefault(s =>
                    string.Equals(s.SessionId, id, StringComparison.OrdinalIgnoreCase)) is not { View: not null } session)
                throw new InvalidOperationException($"No open session '{id}'. Call session_list.");
            if (position < 0 || position >= sessions.Count)
            {
                throw new InvalidOperationException(
                    $"'position' must be between 0 and {sessions.Count - 1}.");
            }

            MainWindow.MoveTerminalSession(session.Tab, position);
            var reordered = MainWindow.EnumerateTerminalSessions();
            return new JsonObject
            {
                ["session"] = session.SessionId,
                ["position"] = position,
                ["active"] = ReferenceEquals(session.Tab, MainWindow.SelectedTerminalTab),
                ["sessions"] = new JsonArray(
                    reordered.Select(item => JsonValue.Create(item.SessionId)).ToArray()),
            };
        }).ConfigureAwait(false);

        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<IAgentRemoteTools> ResolveToolsAsync(JsonObject args) =>
        (await ResolveSessionViewAsync(args).ConfigureAwait(false)).AgentRemoteTools;

    /// <summary>Resolves the session an in-session tool addresses, by id or by connection path.</summary>
    private static async Task<TerminalView> ResolveSessionViewAsync(JsonObject args)
    {
        var id = args["session"]?.GetValue<string>();
        var connection = NormalizeTreePath(args["connection"]?.GetValue<string>());

        return await OnUiAsync(() =>
        {
            var sessions = MainWindow.EnumerateTerminalSessions();
            if (sessions.Count == 0)
                throw new InvalidOperationException("No terminal session is open. Call session_open first.");

            if (!string.IsNullOrWhiteSpace(id))
            {
                return sessions.FirstOrDefault(s =>
                    string.Equals(s.SessionId, id, StringComparison.OrdinalIgnoreCase)) is { View: not null } match
                    ? match.View
                    : throw new InvalidOperationException($"No open session '{id}'. Call session_list.");
            }

            if (connection.Length > 0)
            {
                // 'vps/bwg' also matches its duplicated tabs 'vps/bwg (2)'; prefer the first.
                var byConnection = sessions
                    .Where(s => string.Equals(s.SessionId, connection, StringComparison.OrdinalIgnoreCase)
                                || s.SessionId.StartsWith(connection + " (", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (byConnection.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"'{connection}' has no open session. Call session_open first.");
                }

                return byConnection[0].View;
            }

            if (sessions.Count == 1)
                return sessions[0].View;

            throw new InvalidOperationException(
                $"{sessions.Count} sessions are open; pass 'session' or 'connection'. Call session_list.");
        }).ConfigureAwait(false);
    }

    private static async Task<JsonObject> InSessionAsync(
        JsonObject args,
        Func<IAgentRemoteTools, JsonObject, Task<string>> action)
    {
        var tools = await ResolveToolsAsync(args).ConfigureAwait(false);
        return ToolText(await action(tools, args).ConfigureAwait(false));
    }

    private static async Task<JsonObject> RunCommandAsync(
        JsonObject args,
        CancellationToken cancellationToken)
    {
        var command = McpHost.RequiredString(args, "command");
        int? timeout = args["timeout_seconds"] is { } node ? node.GetValue<int>() : null;
        var tools = await ResolveToolsAsync(args).ConfigureAwait(false);

        return ToolText(await tools.RunCommandAsync(command, timeout, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<JsonObject> RunCommandBatchAsync(
        JsonObject args,
        CancellationToken cancellationToken)
    {
        var command = McpHost.RequiredString(args, "command");
        int? timeout = args["timeout_seconds"] is { } timeoutNode
            ? timeoutNode.GetValue<int>()
            : null;
        var openMissing = args["open_missing"]?.GetValue<bool>() ?? true;
        var maxParallel = Math.Clamp(args["max_parallel"]?.GetValue<int>() ?? 4, 1, 16);
        var connections = (args["connections"] as JsonArray)?
            .Select(node => NormalizeTreePath(node?.GetValue<string>()))
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (connections.Count == 0)
            return ToolText("'connections' must list at least one connection tree path.", isError: true);

        using var gate = new SemaphoreSlim(maxParallel, maxParallel);
        async Task<JsonObject> RunOneAsync(string connection)
        {
            var result = new JsonObject { ["connection"] = connection };
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var view = await ResolveOrOpenSessionAsync(connection, openMissing).ConfigureAwait(false);
                result["output"] = await view.AgentRemoteTools
                    .RunCommandAsync(command, timeout, cancellationToken)
                    .ConfigureAwait(false);
                result["status"] = "ok";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result["status"] = "error";
                result["error"] = ex.Message;
            }
            finally
            {
                gate.Release();
            }

            return result;
        }

        var results = await Task.WhenAll(connections.Select(RunOneAsync)).ConfigureAwait(false);
        return ToolText(new JsonObject
        {
            ["command"] = command,
            ["succeeded"] = results.Count(result => result["status"]?.GetValue<string>() == "ok"),
            ["total"] = results.Length,
            ["results"] = new JsonArray(results.Cast<JsonNode>().ToArray()),
        }.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> TransferAsync(
        JsonObject args,
        bool isUpload,
        CancellationToken cancellationToken)
    {
        var sources = (args["sources"] as JsonArray)?
            .Select(node => node?.GetValue<string>() ?? "")
            .Where(value => value.Length > 0)
            .ToList() ?? [];
        if (sources.Count == 0)
            return ToolText("'sources' must list at least one file path.", isError: true);

        var destination = args["destination"]?.GetValue<string>();
        var tools = await ResolveToolsAsync(args).ConfigureAwait(false);
        var transfer = new AgentFileTransfer(isUpload, sources, string.IsNullOrWhiteSpace(destination) ? null : destination);
        return ToolText(await tools.TransferFilesAsync(transfer, cancellationToken).ConfigureAwait(false));
    }

    #endregion
}
