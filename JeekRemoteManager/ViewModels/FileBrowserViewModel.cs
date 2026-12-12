using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Services;
using Renci.SshNet.Common;

namespace JeekRemoteManager.ViewModels;

/// <summary>One row in the remote file list.</summary>
public sealed partial class RemoteFileEntry : ObservableObject
{
    public RemoteFileEntry(
        string name, string fullPath, bool isDirectory, bool isSymlink,
        long length, DateTime modified, string permissions)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsSymlink = isSymlink;
        Length = length;
        Modified = modified;
        Permissions = permissions;
        _editName = name;
    }

    /// <summary>True while this row shows the inline rename editor.</summary>
    [ObservableProperty]
    private bool _isNameEditing;

    [ObservableProperty]
    private string _editName;

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsSymlink { get; }
    public long Length { get; }
    public DateTime Modified { get; }
    public string Permissions { get; }

    public string SizeText => IsDirectory ? "" : FileBrowserViewModel.FormatSize(Length);
    public string ModifiedText => Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string DetailsTip => string.IsNullOrEmpty(Permissions)
        ? $"{Name}\n{ModifiedText}"
        : $"{Name}\n{ModifiedText}   {Permissions}";
    public string IconKind => IsSymlink ? "Link" : IsDirectory ? "Folder" : "File";
}

/// <summary>One queued/running/finished SFTP transfer shown in the transfer strip.</summary>
public sealed partial class FileTransferItem : ObservableObject
{
    public FileTransferItem(string fileName, bool isUpload)
    {
        FileName = fileName;
        IsUpload = isUpload;
        _statusText = Localizer.Get("TransferQueued");
    }

    public string FileName { get; }
    public bool IsUpload { get; }
    public string DirectionGlyph => IsUpload ? "" : "";

    internal string LocalPath = "";
    internal string RemotePath = "";
    /// <summary>Remote directory chain created before an upload (for folder uploads).</summary>
    internal string? EnsureRemoteDirectory;
    /// <summary>Remote directory the upload lands in, to auto-refresh the listing.</summary>
    internal string? TargetRemoteDirectory;
    internal long TotalBytes;
    internal bool OpenWhenDone;
    /// <summary>After a download completes, watch the local file and auto-upload saves.</summary>
    internal bool WatchForEdits;
    private readonly object _cancellationGate = new();
    private bool _cancellationDisposed;
    internal readonly CancellationTokenSource Cancellation = new();

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _statusText;

    /// <summary>True once completed/failed/canceled — hides the cancel button.</summary>
    [ObservableProperty]
    private bool _isFinished;

    [RelayCommand]
    private void Cancel() => CancelSafely();

    internal void CancelSafely()
    {
        lock (_cancellationGate)
        {
            if (!_cancellationDisposed)
                Cancellation.Cancel();
        }
    }

    internal void DisposeCancellation()
    {
        lock (_cancellationGate)
        {
            if (_cancellationDisposed)
                return;
            _cancellationDisposed = true;
            Cancellation.Dispose();
        }
    }
}

/// <summary>
/// Drives the file browser panel that lives under a terminal tab. Uses two
/// lazily-connected <see cref="IFileSystemSession"/>s (SFTP for SSH tabs,
/// \\wsl.localhost for WSL tabs): one for browsing (listings, rename, delete —
/// always responsive) and one for transfers (uploads/downloads run sequentially
/// on it without blocking the listing).
/// </summary>
public partial class FileBrowserViewModel : ViewModelBase, IDisposable
{
    private readonly Func<IFileSystemSession> _createSession;
    private readonly Action<string> _openDirectoryInTerminal;
    private readonly SemaphoreSlim _transferPump = new(1, 1);
    // Listings of directories visited this session: navigation into a cached
    // directory renders instantly and revalidates in the background.
    private readonly Dictionary<string, List<RemoteFileEntry>> _listingCache = new();
    // Live remote-edit sessions, keyed by remote path: local file watched, saves
    // auto-uploaded. Torn down with the panel.
    private readonly Dictionary<string, RemoteEditSession> _editSessions = new();
    private readonly string _editWorkspace = Guid.NewGuid().ToString("N");
    private IFileSystemSession? _browseSession;
    private IFileSystemSession? _transferSession;
    private CancellationTokenSource? _hiddenSessionRelease;
    private int _activeSessionOperations;
    private int _busyCount;
    private long _loadGeneration;
    private bool _isPanelVisible;
    private bool _sessionsReleasedWhileHidden;
    private bool _loadedOnce;
    private bool _disposed;

    private const int ListingCacheCapacity = 256;
    internal TimeSpan HiddenSessionIdleTimeoutForDebug { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Runs a mutation through the same path the delete/rename/chmod commands
    /// use, so the Debug MCP can verify the retry policy those operations get.</summary>
    internal Task DebugRunBrowseOperationAsync(Action<IFileSystemOps> operation) =>
        RunBrowseOperationAsync(operation);

    public FileBrowserViewModel(
        Func<IFileSystemSession> createSession,
        Action<string> openDirectoryInTerminal,
        string connectionLabel,
        Func<string?>? getEditorPath = null)
    {
        _createSession = createSession;
        _openDirectoryInTerminal = openDirectoryInTerminal;
        _getEditorPath = getEditorPath;
        ConnectionLabel = connectionLabel;
        // Sessions connect lazily, so creating the browse one up front is free and
        // lets the view know immediately whether to show permission features.
        _browseSession = createSession();
        SupportsPermissions = _browseSession.SupportsPermissions;
    }

    private readonly Func<string?>? _getEditorPath;

    /// <summary>False when the backend cannot read/change Unix permissions (WSL over
    /// UNC): the permissions column and chmod command are hidden.</summary>
    public bool SupportsPermissions { get; }

    /// <summary>"user@host" of the direct SFTP target, shown in the path bar so it
    /// stays obvious the panel does not follow jumps made inside the terminal.</summary>
    public string ConnectionLabel { get; }

    public BulkObservableCollection<RemoteFileEntry> Items { get; } = new();
    public ObservableCollection<FileTransferItem> Transfers { get; } = new();

    [ObservableProperty]
    private string _currentPath = "";

    /// <summary>The editable path box; reset to <see cref="CurrentPath"/> when navigation fails.</summary>
    [ObservableProperty]
    private string _pathInput = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _statusText;

    public bool HasStatus => !string.IsNullOrEmpty(StatusText);

    partial void OnStatusTextChanged(string? value) => OnPropertyChanged(nameof(HasStatus));

    [ObservableProperty]
    private bool _hasTransfers;

    // Interactions supplied by the view (pickers and dialogs need a TopLevel).
    public Func<Task<IReadOnlyList<string>>>? PickUploadFilesAsync { get; set; }
    public Func<Task<string?>>? PickDownloadFolderAsync { get; set; }
    public Func<string, string, string, Task<string?>>? PromptAsync { get; set; }
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }
    public Func<IReadOnlyList<RemoteFileEntry>>? GetSelection { get; set; }
    public Func<string, Task>? SetClipboardTextAsync { get; set; }

    /// <summary>True when keyboard focus is currently inside the file list (view-supplied).</summary>
    public Func<bool>? IsListFocused { get; set; }

    /// <summary>Puts keyboard focus back on the file list (view-supplied). Reloading the
    /// listing rebuilds every row, which silently drops focus if it was on a row.</summary>
    public Action? RequestFocusList { get; set; }

    /// <summary>Selects an entry in the list and scrolls it into view (view-supplied).</summary>
    public Action<RemoteFileEntry>? RequestSelectEntry { get; set; }

    /// <summary>Focuses the path box and selects its text (view-supplied), so a failed
    /// navigation leaves the bad path ready to correct instead of dropping focus.</summary>
    public Action? RequestFocusPathInput { get; set; }

    /// <summary>Focuses the row's inline rename editor and selects the name stem
    /// (view-supplied).</summary>
    public Action<RemoteFileEntry>? RequestBeginRename { get; set; }

    private IReadOnlyList<RemoteFileEntry> Selection =>
        GetSelection?.Invoke() ?? Array.Empty<RemoteFileEntry>();

    /// <summary>First open of the panel: connect and show the home directory.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_disposed)
            return;

        if (_loadedOnce)
        {
            if (!_sessionsReleasedWhileHidden)
                return;

            _sessionsReleasedWhileHidden = false;
            await LoadDirectoryAsync(
                string.IsNullOrEmpty(CurrentPath) ? null : CurrentPath,
                bypassCache: true);
            return;
        }

        await LoadDirectoryAsync(null);
    }

    /// <summary>Marks the browser visible and cancels pending idle teardown.</summary>
    public void NotifyPanelShown()
    {
        _isPanelVisible = true;
        CancelHiddenSessionRelease();
    }

    /// <summary>Marks the browser hidden. Connected SFTP sessions are recycled after
    /// an idle grace period, but never during browsing, transfer, or remote editing.</summary>
    public void NotifyPanelHidden()
    {
        _isPanelVisible = false;
        ScheduleHiddenSessionRelease();
    }

    public bool HasBrowseSession => _browseSession is not null;

    public bool HasTransferSession => _transferSession is not null;

    // ---- Navigation ----

    [RelayCommand]
    private Task GoUpAsync()
    {
        if (string.IsNullOrEmpty(CurrentPath) || CurrentPath == "/")
            return Task.CompletedTask;

        // Land with the directory we just left selected, the file-manager convention.
        return LoadDirectoryAsync(ParentOf(CurrentPath), selectName: NameOf(CurrentPath));
    }

    [RelayCommand]
    private Task GoHomeAsync() => LoadDirectoryAsync(_browseSession?.HomePath);

    [RelayCommand]
    private Task RefreshAsync() =>
        string.IsNullOrEmpty(CurrentPath)
            ? EnsureLoadedAsync()
            : LoadDirectoryAsync(CurrentPath, bypassCache: true);

    [RelayCommand]
    private async Task NavigateToInputAsync()
    {
        var input = PathInput?.Trim();
        if (string.IsNullOrEmpty(input))
            return;

        string target;
        if (input == "~" || input.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = _browseSession?.HomePath;
            target = home is null
                ? input
                : input.Length == 1 ? home : CombineRemote(home, input[2..]);
        }
        else
        {
            target = NormalizeRemotePath(input, CurrentPath);
        }

        if (!await LoadDirectoryAsync(target))
            RequestFocusPathInput?.Invoke();
    }

    [RelayCommand]
    private async Task OpenSelectedAsync()
    {
        if (Selection.FirstOrDefault() is not { } entry)
            return;

        if (entry.IsDirectory)
        {
            await LoadDirectoryAsync(entry.FullPath);
            return;
        }

        // A symlink's readdir attributes describe the link itself, so its target
        // kind is unknown: try to enter it as a directory, fall back to a file.
        if (entry.IsSymlink && await LoadDirectoryAsync(entry.FullPath))
            return;

        DownloadAndOpen(entry);
    }

    /// <summary>Loads <paramref name="path"/> (null = remote home) into the list,
    /// selecting the entry named <paramref name="selectName"/> when given. A cached
    /// listing renders instantly and revalidates in the background; explicit
    /// refreshes and post-mutation reloads set <paramref name="bypassCache"/>.
    /// Returns false and keeps the current listing when it fails.</summary>
    private void BeginBusy()
    {
        _busyCount++;
        IsBusy = true;
    }

    private void EndBusy()
    {
        if (_busyCount > 0)
            _busyCount--;
        if (!_disposed)
            IsBusy = _busyCount > 0;
    }

    private async Task<bool> LoadDirectoryAsync(
        string? path, string? selectName = null, bool bypassCache = false)
    {
        if (_disposed)
            return false;

        var generation = ++_loadGeneration;
        var hasTildePrefix = path is not null
            && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal));

        // Rebuilding the rows destroys a focused row's container and loses
        // keyboard focus, so remember whether the list had it and restore after.
        var hadFocus = IsListFocused?.Invoke() == true;

        if (path is not null && !hasTildePrefix && !bypassCache && _listingCache.TryGetValue(path, out var cached))
        {
            ApplyListing(path, cached, selectName);
            if (hadFocus)
                RequestFocusList?.Invoke();
            QueueRevalidate(path);
            return true;
        }

        BeginBusy();
        if (!_loadedOnce)
            StatusText = L("FileBrowserConnecting");

        try
        {
            var session = _browseSession ??= _createSession();
            var (target, entries) = await RunSessionAsync(
                session,
                ops =>
                {
                    var dir = path is null
                        ? (session.HomePath ?? ops.WorkingDirectory)
                        : hasTildePrefix
                            ? NormalizeRemotePath(
                                path.Length == 1
                                    ? (session.HomePath ?? ops.WorkingDirectory)
                                    : CombineRemote(session.HomePath ?? ops.WorkingDirectory, path[2..]),
                                CurrentPath)
                            : path;
                    return (dir, ListEntries(ops, dir));
                },
                FileSystemRetry.Idempotent);

            if (_disposed || generation != _loadGeneration)
                return false;

            CacheListing(target, entries);
            ApplyListing(target, entries, selectName);

            if (hadFocus)
                RequestFocusList?.Invoke();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _loadGeneration)
                StatusText = ex.Message;
            return false;
        }
        finally
        {
            EndBusy();
        }
    }

    private void ApplyListing(string path, List<RemoteFileEntry> entries, string? selectName)
    {
        // Don't clobber a path the user is in the middle of typing.
        var pathBoxUntouched = PathInput == CurrentPath;

        Items.ReplaceAll(entries);

        CurrentPath = path;
        if (pathBoxUntouched)
            PathInput = path;
        _loadedOnce = true;
        StatusText = entries.Count == 0 ? L("FileBrowserEmptyDir") : null;

        if (selectName is not null
            && Items.FirstOrDefault(e => e.Name == selectName) is { } match)
        {
            RequestSelectEntry?.Invoke(match);
        }
    }

    private void CacheListing(string path, List<RemoteFileEntry> entries)
    {
        // Only a new directory needs a slot. Revalidating a cached directory
        // at capacity should leave the other listings intact.
        if (_listingCache.Count >= ListingCacheCapacity && !_listingCache.ContainsKey(path))
            _listingCache.Clear();
        _listingCache[path] = entries;
    }

    // Background revalidation is coalesced: rapid navigation through several cached
    // directories must not pile one listing request per hop onto the serialized
    // session queue. Only the most recent target is (re)validated; intermediate
    // stops keep their cached listing until the next visit. Both fields are touched
    // on the UI thread only.
    private string? _revalidateTarget;
    private bool _revalidateRunning;

    private void QueueRevalidate(string path)
    {
        _revalidateTarget = path;
        if (_revalidateRunning)
            return;
        _revalidateRunning = true;
        _ = RunRevalidateLoopAsync();
    }

    private async Task RunRevalidateLoopAsync()
    {
        try
        {
            while (!_disposed && _revalidateTarget is { } path)
            {
                _revalidateTarget = null;
                await RevalidateListingAsync(path);
            }
        }
        finally
        {
            _revalidateRunning = false;
        }
    }

    /// <summary>Refreshes a cached listing in the background; when the fresh data
    /// differs and the user is still in that directory, swaps it in while keeping
    /// selection and focus.</summary>
    private async Task RevalidateListingAsync(string path)
    {
        try
        {
            var session = _browseSession ??= _createSession();
            var entries = await RunSessionAsync(
                session,
                ops => ListEntries(ops, path),
                FileSystemRetry.Idempotent);
            if (_disposed)
                return;

            CacheListing(path, entries);
            if (CurrentPath != path || ListingMatchesItems(entries))
                return;

            var hadFocus = IsListFocused?.Invoke() == true;
            ApplyListing(path, entries, Selection.FirstOrDefault()?.Name);
            if (hadFocus)
                RequestFocusList?.Invoke();
        }
        catch
        {
            // Best-effort refresh: the cached view stays; a real failure will
            // surface on the next explicit operation.
        }
    }

    private bool ListingMatchesItems(List<RemoteFileEntry> entries)
    {
        if (entries.Count != Items.Count)
            return false;

        for (var i = 0; i < entries.Count; i++)
        {
            var a = entries[i];
            var b = Items[i];
            if (a.Name != b.Name
                || a.IsDirectory != b.IsDirectory
                || a.IsSymlink != b.IsSymlink
                || a.Length != b.Length
                || a.Modified != b.Modified
                || a.Permissions != b.Permissions)
            {
                return false;
            }
        }

        return true;
    }

    private static List<RemoteFileEntry> ListEntries(IFileSystemOps ops, string path)
    {
        var entries = new List<RemoteFileEntry>();
        foreach (var file in ops.ListDirectory(path))
        {
            entries.Add(new RemoteFileEntry(
                file.Name,
                file.FullName,
                file.IsDirectory,
                file.IsSymbolicLink,
                file.Length,
                file.LastWriteTime,
                file.Permissions));
        }

        entries.Sort((a, b) =>
        {
            var dirs = b.IsDirectory.CompareTo(a.IsDirectory);
            return dirs != 0 ? dirs : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return entries;
    }

    // ---- File operations ----

    [RelayCommand]
    private async Task NewFolderAsync()
    {
        if (PromptAsync is null || string.IsNullOrEmpty(CurrentPath))
            return;

        var hadFocus = IsListFocused?.Invoke() == true;
        var parent = CurrentPath;
        var name = (await PromptAsync(L("NewFolder"), L("FileBrowserNewFolderPrompt"), ""))?.Trim();
        if (string.IsNullOrEmpty(name) || name.Contains('/'))
        {
            // A closing dialog drops focus to the window's first focusable control;
            // the cancel path must hand it back to the list too.
            RestoreListFocus(hadFocus);
            return;
        }

        await RunBrowseOperationAsync(
            ops => ops.CreateDirectory(CombineRemote(parent, name)),
            refocusList: hadFocus,
            selectName: name);
    }

    /// <summary>Starts Explorer-style inline renaming on the selected row; the view
    /// focuses the row's editor via <see cref="RequestBeginRename"/>.</summary>
    [RelayCommand]
    private void RenameSelected()
    {
        if (Selection.FirstOrDefault() is not { } entry)
            return;

        foreach (var item in Items)
            item.IsNameEditing = false;

        entry.EditName = entry.Name;
        entry.IsNameEditing = true;
        RequestBeginRename?.Invoke(entry);
    }

    /// <summary>Applies the inline rename editor's text. No-op when editing already
    /// ended (Escape hides the editor, which also fires its LostFocus).</summary>
    public async Task CommitRenameAsync(RemoteFileEntry entry)
    {
        if (!entry.IsNameEditing)
            return;
        entry.IsNameEditing = false;

        var name = entry.EditName?.Trim();
        if (string.IsNullOrEmpty(name) || name == entry.Name || name.Contains('/'))
        {
            RestoreListFocus(true);
            return;
        }

        var target = CombineRemote(ParentOf(entry.FullPath), name);
        await RunBrowseOperationAsync(
            ops => ops.RenameFile(entry.FullPath, target),
            refocusList: true,
            selectName: name);
    }

    public void CancelRename(RemoteFileEntry entry)
    {
        entry.IsNameEditing = false;
        RestoreListFocus(true);
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        var selection = Selection;
        if (ConfirmAsync is null || selection.Count == 0)
            return;

        var hadFocus = IsListFocused?.Invoke() == true;
        var what = selection.Count == 1
            ? $"'{selection[0].Name}'"
            : L("FileBrowserDeleteMany", selection.Count);
        if (!await ConfirmAsync(L("DialogDeleteTitle"), L("FileBrowserDeletePrompt", what)))
        {
            RestoreListFocus(hadFocus);
            return;
        }

        await RunBrowseOperationAsync(ops =>
        {
            foreach (var entry in selection)
                DeleteRecursive(ops, entry.FullPath, entry.IsDirectory, entry.IsSymlink);
        }, refocusList: hadFocus);
    }

    [RelayCommand]
    private async Task ChangePermissionsAsync()
    {
        var selection = Selection;
        if (PromptAsync is null || selection.Count == 0)
            return;

        var hadFocus = IsListFocused?.Invoke() == true;
        var initial = OctalFromPermissions(selection[0].Permissions);
        var input = (await PromptAsync(L("FileBrowserPermissions"), L("FileBrowserPermissionsPrompt"), initial))?.Trim();
        if (string.IsNullOrEmpty(input) || !Regex.IsMatch(input, "^[0-7]{3,4}$"))
        {
            RestoreListFocus(hadFocus);
            return;
        }

        // SSH.NET accepts the octal digits as written (755), not their bitmask (493).
        var mode = short.Parse(input, CultureInfo.InvariantCulture);
        await RunBrowseOperationAsync(ops =>
        {
            foreach (var entry in selection)
                ops.ChangePermissions(entry.FullPath, mode);
        }, refocusList: hadFocus, selectName: selection[0].Name);
    }

    [RelayCommand]
    private async Task CopyPathAsync()
    {
        var selection = Selection;
        if (SetClipboardTextAsync is null)
            return;

        var text = selection.Count > 0
            ? string.Join(Environment.NewLine, selection.Select(e => e.FullPath))
            : CurrentPath;
        if (!string.IsNullOrEmpty(text))
            await SetClipboardTextAsync(text);
    }

    [RelayCommand]
    private void OpenInTerminal()
    {
        var entry = Selection.FirstOrDefault();
        var path = entry is null ? CurrentPath
            : entry.IsDirectory ? entry.FullPath
            : ParentOf(entry.FullPath);
        if (!string.IsNullOrEmpty(path))
            _openDirectoryInTerminal(path);
    }

    private void RestoreListFocus(bool hadFocus)
    {
        if (hadFocus)
            RequestFocusList?.Invoke();
    }

    /// <summary>Runs a mutation on the browse session and refreshes the listing,
    /// optionally selecting <paramref name="selectName"/> and putting focus back on
    /// the list (dialogs shown before the operation take focus away from it);
    /// failures land in the status line.</summary>
    private async Task RunBrowseOperationAsync(
        Action<IFileSystemOps> operation, bool refocusList = false, string? selectName = null)
    {
        if (_disposed)
            return;

        BeginBusy();
        try
        {
            var session = _browseSession ??= _createSession();
            await RunSessionAsync(session, ops =>
            {
                operation(ops);
                return true;
            });
        }
        catch (Exception ex)
        {
            if (!_disposed)
                StatusText = ex.Message;
            return;
        }
        finally
        {
            EndBusy();
        }

        if (string.IsNullOrEmpty(CurrentPath))
            await EnsureLoadedAsync();
        else
            await LoadDirectoryAsync(CurrentPath, selectName, bypassCache: true);

        if (refocusList)
            RequestFocusList?.Invoke();
    }

    private static void DeleteRecursive(IFileSystemOps ops, string path, bool isDirectory, bool isSymlink)
    {
        // A symlink is removed as a file (never followed), so a linked directory's
        // contents survive.
        if (!isDirectory || isSymlink)
        {
            ops.DeleteFile(path);
            return;
        }

        foreach (var child in ops.ListDirectory(path))
            DeleteRecursive(ops, child.FullName, child.IsDirectory, child.IsSymbolicLink);

        ops.DeleteDirectory(path);
    }

    // ---- Transfers ----

    [RelayCommand]
    private async Task UploadAsync()
    {
        if (PickUploadFilesAsync is null || string.IsNullOrEmpty(CurrentPath))
            return;

        var files = await PickUploadFilesAsync();
        if (files.Count > 0)
            await QueueUploadLocalPathsAsync(files);
    }

    /// <summary>Queues local files (and folders, recursively) for upload into the
    /// current remote directory. Also the drop target handler.</summary>
    public async Task QueueUploadLocalPathsAsync(IReadOnlyList<string> localPaths)
    {
        var remoteDir = CurrentPath;
        if (_disposed || string.IsNullOrEmpty(remoteDir))
            return;

        foreach (var path in localPaths)
        {
            if (File.Exists(path))
            {
                EnqueueUpload(path, CombineRemote(remoteDir, Path.GetFileName(path)), null, remoteDir);
                continue;
            }

            if (!Directory.Exists(path))
                continue;

            // Expand the folder off the UI thread; big trees can take a while.
            var root = Path.TrimEndingDirectorySeparator(path);
            var rootName = Path.GetFileName(root);
            List<(string Local, string Remote, string RemoteDir)> expanded;
            try
            {
                expanded = await Task.Run(() =>
                    Directory.EnumerateFiles(root, "*", new EnumerationOptions
                        {
                            RecurseSubdirectories = true,
                            AttributesToSkip = FileAttributes.ReparsePoint,
                            IgnoreInaccessible = false,
                        })
                        .Select(file =>
                        {
                            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                            var remote = CombineRemote(remoteDir, rootName + "/" + relative);
                            return (file, remote, ParentOf(remote));
                        })
                        .ToList());
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
                continue;
            }

            if (_disposed)
                return;

            foreach (var (local, remote, dir) in expanded)
                EnqueueUpload(local, remote, dir, remoteDir);
        }
    }

    private void EnqueueUpload(string localPath, string remotePath, string? ensureRemoteDir, string targetRemoteDir)
    {
        var item = new FileTransferItem(Path.GetFileName(localPath), isUpload: true)
        {
            LocalPath = localPath,
            RemotePath = remotePath,
            EnsureRemoteDirectory = ensureRemoteDir,
            TargetRemoteDirectory = targetRemoteDir,
            TotalBytes = TryGetFileLength(localPath),
        };
        Enqueue(item);
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        var selection = Selection;
        if (PickDownloadFolderAsync is null || selection.Count == 0)
            return;

        var folder = await PickDownloadFolderAsync();
        if (_disposed || string.IsNullOrEmpty(folder))
            return;

        foreach (var entry in selection)
        {
            if (_disposed)
                return;

            if (!entry.IsDirectory)
            {
                EnqueueDownload(entry.FullPath, Path.Combine(folder, SanitizeLocalFileName(entry.Name)), entry.Length, openWhenDone: false);
                continue;
            }

            // Expand the remote folder on the transfer session so the listing
            // session stays free for browsing.
            var remoteRoot = entry.FullPath;
            var localRoot = Path.Combine(folder, SanitizeLocalFileName(entry.Name));
            try
            {
                var session = _transferSession ??= _createSession();
                var files = await RunSessionAsync(
                    session,
                    ops =>
                    {
                        var found = new List<(string Remote, string Relative, long Length)>();
                        CollectFilesRecursive(ops, remoteRoot, "", found);
                        return found;
                    },
                    FileSystemRetry.Idempotent);

                if (_disposed)
                    return;

                foreach (var (remote, relative, length) in files)
                {
                    var local = Path.Combine(localRoot, SanitizeLocalRelativePath(relative));
                    EnqueueDownload(remote, local, length, openWhenDone: false);
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    StatusText = ex.Message;
            }
        }
    }

    private static void CollectFilesRecursive(
        IFileSystemOps ops, string path, string relativePrefix,
        List<(string Remote, string Relative, long Length)> found)
    {
        foreach (var child in ops.ListDirectory(path))
        {
            if (child.IsSymbolicLink)
                continue;
            var relative = relativePrefix.Length == 0 ? child.Name : relativePrefix + "/" + child.Name;
            if (child.IsDirectory)
                CollectFilesRecursive(ops, child.FullName, relative, found);
            else
                found.Add((child.FullName, relative, child.Length));
        }
    }

    /// <summary>Double-clicked file: download to a unique temp folder, then open it
    /// with the local shell association.</summary>
    private void DownloadAndOpen(RemoteFileEntry entry)
    {
        var tempDir = Path.Combine(
            DebugInstanceContext.RuntimeTempRoot, "sftp", Guid.NewGuid().ToString("N"));
        EnqueueDownload(entry.FullPath, Path.Combine(tempDir, SanitizeLocalFileName(entry.Name)), entry.Length, openWhenDone: true);
    }

    // ---- Remote editing (F4): download, open locally, auto-upload saves ----

    [RelayCommand]
    private void EditSelected()
    {
        if (Selection.FirstOrDefault() is not { IsDirectory: false } entry)
            return;

        // Already being edited: just bring the local copy up again.
        if (_editSessions.TryGetValue(entry.FullPath, out var existing))
        {
            TryOpenLocalFile(existing.LocalPath);
            return;
        }

        // Already downloading for remote edit: avoid queuing a duplicate download.
        if (Transfers.Any(t => !t.IsFinished && !t.IsUpload && t.WatchForEdits
                && string.Equals(t.RemotePath, entry.FullPath, StringComparison.Ordinal)))
        {
            return;
        }

        var item = new FileTransferItem(entry.Name, isUpload: false)
        {
            RemotePath = entry.FullPath,
            LocalPath = BuildEditLocalPath(entry.FullPath, entry.Name),
            TotalBytes = entry.Length,
            OpenWhenDone = true,
            WatchForEdits = true,
        };
        Enqueue(item);
    }

    /// <summary>Stable per-remote-file local path, so re-editing the same file reuses
    /// one working copy instead of littering the temp directory.</summary>
    private string BuildEditLocalPath(string remotePath, string name)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(remotePath)))[..24];
        return Path.Combine(DebugInstanceContext.RuntimeTempRoot, "edit", _editWorkspace, hash, SanitizeLocalFileName(name));
    }

    private void StartEditWatch(string remotePath, string localPath)
    {
        if (_disposed || _editSessions.ContainsKey(remotePath))
            return;

        var watcher = new FileSystemWatcher(
            Path.GetDirectoryName(localPath)!, Path.GetFileName(localPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };

        _editSessions[remotePath] = new RemoteEditSession(watcher, localPath, () =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && File.Exists(localPath))
                    EnqueueUpload(localPath, remotePath, null, ParentOf(remotePath));
            }));

        watcher.EnableRaisingEvents = true;
        StatusText = L("FileBrowserEditing", Path.GetFileName(localPath));
    }

    /// <summary>Watches one locally-edited file and requests an upload shortly after
    /// the last write settles — editors save in bursts (truncate+write, or a temp
    /// file renamed over the target), so the signal is debounced.</summary>
    private sealed class RemoteEditSession : IDisposable
    {
        private readonly object _gate = new();
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _debounce;
        private bool _disposed;

        public RemoteEditSession(FileSystemWatcher watcher, string localPath, Action uploadRequested)
        {
            _watcher = watcher;
            LocalPath = localPath;
            _debounce = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                }
                uploadRequested();
            }, null, Timeout.Infinite, Timeout.Infinite);
            watcher.Changed += (_, _) => Touch();
            watcher.Created += (_, _) => Touch();
            watcher.Renamed += (_, _) => Touch();
        }

        public string LocalPath { get; }

        private void Touch()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _debounce.Change(600, Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }

            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch
            {
                // Watcher teardown is best-effort.
            }

            lock (_gate)
            {
                _debounce.Dispose();
            }
        }
    }

    private void EnqueueDownload(string remotePath, string localPath, long length, bool openWhenDone)
    {
        var item = new FileTransferItem(Path.GetFileName(localPath), isUpload: false)
        {
            RemotePath = remotePath,
            LocalPath = localPath,
            TotalBytes = length,
            OpenWhenDone = openWhenDone,
        };
        Enqueue(item);
    }

    private void Enqueue(FileTransferItem item)
    {
        Transfers.Add(item);
        HasTransfers = true;
        _ = RunTransferAsync(item);
    }

    private async Task RunTransferAsync(FileTransferItem item)
    {
        await _transferPump.WaitAsync();
        try
        {
            if (_disposed || item.Cancellation.IsCancellationRequested)
            {
                SetTransferState(item, L("TransferCanceled"), finished: true);
                return;
            }

            var session = _transferSession ??= _createSession();
            // Replayable: ExecuteTransfer reopens the local file and re-uploads from the
            // start, so a retry produces the same result rather than a truncated file.
            await RunSessionAsync(
                session,
                ops =>
                {
                    ExecuteTransfer(ops, item);
                    return true;
                },
                FileSystemRetry.Idempotent,
                item.Cancellation.Token);

            SetTransferState(item, L("TransferCompleted"), finished: true, progress: 100);

            if (item.IsUpload)
            {
                if (item.TargetRemoteDirectory == CurrentPath && !_disposed)
                    await Dispatcher.UIThread.InvokeAsync(() => _ = RefreshAsync());
            }
            else if (item.OpenWhenDone)
            {
                TryOpenLocalFile(item.LocalPath);
                if (item.WatchForEdits)
                {
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            StartEditWatch(item.RemotePath, item.LocalPath));
                    }
                    catch (Exception ex)
                    {
                        if (!_disposed)
                            await Dispatcher.UIThread.InvokeAsync(() => StatusText = ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            SetTransferState(item, L("TransferCanceled"), finished: true);
        }
        catch (Exception ex)
        {
            SetTransferState(item, L("TransferFailed", ex.Message), finished: true);
        }
        finally
        {
            item.DisposeCancellation();
            _transferPump.Release();
            ScheduleHiddenSessionRelease();
        }
    }

    private async Task<T> RunSessionAsync<T>(
        IFileSystemSession session,
        Func<IFileSystemOps, T> operation,
        FileSystemRetry retry = FileSystemRetry.Once,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _activeSessionOperations);
        try
        {
            return await session.RunAsync(operation, retry, cancellationToken);
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeSessionOperations) == 0)
                Dispatcher.UIThread.Post(ScheduleHiddenSessionRelease);
        }
    }

    /// <summary>Runs on the transfer session's worker thread. Cancellation is delivered
    /// by throwing out of the progress callback — SSH.NET's transfer loops have no
    /// token parameter.</summary>
    private void ExecuteTransfer(IFileSystemOps ops, FileTransferItem item)
    {
        var throttle = Stopwatch.StartNew();
        var total = item.TotalBytes;

        void Report(ulong transferred)
        {
            item.Cancellation.Token.ThrowIfCancellationRequested();
            if (throttle.ElapsedMilliseconds < 100)
                return;
            throttle.Restart();

            var done = (long)transferred;
            Dispatcher.UIThread.Post(() =>
            {
                item.Progress = total > 0 ? Math.Min(100, done * 100.0 / total) : 0;
                item.StatusText = $"{FormatSize(done)} / {FormatSize(total)}";
            });
        }

        if (item.IsUpload)
        {
            if (item.EnsureRemoteDirectory is not null)
                EnsureRemoteDirectories(ops, item.EnsureRemoteDirectory);

            // FileShare.ReadWrite lets uploads succeed even while an external editor keeps the file open.
            using var local = new FileStream(
                item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            item.TotalBytes = total = local.Length;
            ops.UploadFile(local, item.RemotePath, Report);
        }
        else
        {
            var directory = Path.GetDirectoryName(item.LocalPath)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, Path.GetRandomFileName());
            var local = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (local)
                    ops.DownloadFile(item.RemotePath, local, Report);
                item.Cancellation.Token.ThrowIfCancellationRequested();
                File.Move(temporary, item.LocalPath, overwrite: true);
            }
            finally
            {
                TryDeleteLocalFile(temporary);
            }
        }
    }

    private static void EnsureRemoteDirectories(IFileSystemOps ops, string path)
    {
        var current = "";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            if (ops.Exists(current))
                continue;
            try
            {
                ops.CreateDirectory(current);
            }
            catch (Exception ex) when (ex is SshException or IOException)
            {
                // Lost a creation race, or the parent chain exists with odd
                // permissions — the upload itself will surface a real failure.
            }
        }
    }

    private void SetTransferState(FileTransferItem item, string status, bool finished, double? progress = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            item.StatusText = status;
            item.IsFinished = finished;
            if (progress is { } value)
                item.Progress = value;
            if (finished)
                ScheduleHiddenSessionRelease();
        });
    }

    private void ScheduleHiddenSessionRelease()
    {
        if (_disposed || _isPanelVisible || !SupportsPermissions)
            return;

        CancelHiddenSessionRelease();
        var cancellation = new CancellationTokenSource();
        _hiddenSessionRelease = cancellation;
        _ = ReleaseHiddenSessionsAfterDelayAsync(cancellation);
    }

    private async Task ReleaseHiddenSessionsAfterDelayAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(HiddenSessionIdleTimeoutForDebug, cancellation.Token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_hiddenSessionRelease, cancellation))
                {
                    _hiddenSessionRelease = null;
                    ReleaseHiddenSessionsIfIdle();
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Panel reopened or later activity restarted the idle window.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private bool ReleaseHiddenSessionsIfIdle()
    {
        if (_disposed
            || _isPanelVisible
            || !SupportsPermissions
            || IsBusy
            || _revalidateRunning
            || Volatile.Read(ref _activeSessionOperations) != 0
            || _editSessions.Count != 0
            || Transfers.Any(transfer => !transfer.IsFinished))
        {
            return false;
        }

        var browse = _browseSession;
        var transfer = _transferSession;
        _browseSession = null;
        _transferSession = null;
        _sessionsReleasedWhileHidden |= browse is not null || transfer is not null;
        browse?.Dispose();
        transfer?.Dispose();
        return browse is not null || transfer is not null;
    }

    private void CancelHiddenSessionRelease()
    {
        var cancellation = _hiddenSessionRelease;
        _hiddenSessionRelease = null;
        if (cancellation is null)
            return;
        cancellation.Cancel();
    }

    [RelayCommand]
    private void ClearFinishedTransfers()
    {
        for (var i = Transfers.Count - 1; i >= 0; i--)
        {
            if (Transfers[i].IsFinished)
                Transfers.RemoveAt(i);
        }

        HasTransfers = Transfers.Count > 0;
    }

    private void TryOpenLocalFile(string path)
    {
        try
        {
            // A configured editor takes precedence; blank/missing falls back to
            // the system file association.
            var editor = _getEditorPath?.Invoke();
            if (!string.IsNullOrWhiteSpace(editor) && File.Exists(editor))
            {
                var info = new ProcessStartInfo(editor);
                info.ArgumentList.Add(path);
                using var _ = Process.Start(info);
                return;
            }

            using var shellProcess = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // No association or the file vanished; the transfer row already shows
            // where it went.
        }
    }

    private static void TryDeleteLocalFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of a partial download.
        }
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    // ---- Path helpers ----

    private static readonly HashSet<char> InvalidLocalFileNameChars =
        new(Path.GetInvalidFileNameChars().Concat(['/', '\\']));

    internal static string SanitizeLocalFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "_";

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(InvalidLocalFileNameChars.Contains(ch) ? '_' : ch);

        var cleaned = sb.ToString().TrimEnd(' ', '.');
        if (cleaned.Length == 0 || cleaned is "." or "..")
            return "_";
        return ConnectionStore.EscapeWindowsDeviceName(cleaned);
    }

    internal static string SanitizeLocalRelativePath(string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeLocalFileName);
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    internal static string CombineRemote(string directory, string name) =>
        directory == "/" ? "/" + name : directory.TrimEnd('/') + "/" + name;

    internal static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }

    /// <summary>Last path segment ("/home/user/docs" → "docs").</summary>
    internal static string NameOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    /// <summary>Resolves "." and ".." textually; a relative input is taken against
    /// <paramref name="current"/>.</summary>
    internal static string NormalizeRemotePath(string input, string current)
    {
        var combined = input.StartsWith('/') ? input : CombineRemote(
            string.IsNullOrEmpty(current) ? "/" : current, input);

        var stack = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }

        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack);
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return bytes + " B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(value >= 100 ? "F0" : "F1", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>"-rwxr-xr-x" → "755" (or "-rwsr-xr-x" → "4755"), used to prefill the permissions prompt.</summary>
    internal static string OctalFromPermissions(string permissions)
    {
        if (permissions.Length != 10)
            return "644";

        var special = 0;
        var digits = new char[3];
        for (var group = 0; group < 3; group++)
        {
            var value = 0;
            var offset = 1 + group * 3;
            if (permissions[offset] == 'r')
                value += 4;
            if (permissions[offset + 1] == 'w')
                value += 2;
            var exec = permissions[offset + 2];
            if (exec is 'x' or 's' or 't')
                value += 1;
            if ((group == 0 && exec is 's' or 'S'))
                special += 4;
            else if ((group == 1 && exec is 's' or 'S'))
                special += 2;
            else if ((group == 2 && exec is 't' or 'T'))
                special += 1;
            digits[group] = (char)('0' + value);
        }

        return special > 0
            ? (char)('0' + special) + new string(digits)
            : new string(digits);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelHiddenSessionRelease();

        foreach (var transfer in Transfers)
            transfer.CancelSafely();

        foreach (var session in _editSessions.Values)
            session.Dispose();
        _editSessions.Clear();

        _browseSession?.Dispose();
        _transferSession?.Dispose();
        _browseSession = null;
        _transferSession = null;
    }
}
