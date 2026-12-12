using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using JeekRemoteManager.Models;
using JeekTools;

namespace JeekRemoteManager.Services;

/// <summary>
/// One folder of the connections tree, already read from disk: sub-folders and the
/// parsed connections inside it. Reading a whole tree into these off the UI thread is
/// what keeps a rebuild from freezing the window — see <see cref="ConnectionStore.ReadTree"/>.
/// </summary>
public sealed record ConnectionFolderSnapshot(
    string Path,
    IReadOnlyList<ConnectionFolderSnapshot> Folders,
    IReadOnlyList<ConnectionFileSnapshot> Connections);

/// <summary>One connection file and the connection parsed out of it.</summary>
public sealed record ConnectionFileSnapshot(string Path, Connection Connection);

/// <summary>
/// Persists connections on disk as one file per connection, organised into a
/// folder tree. The root lives under the configured Config\Connections folder.
/// </summary>
public class ConnectionStore
{
    public const string FileExtension = ".json";

    public ConnectionStore(string? rootPath = null)
    {
        RootPath = rootPath ?? SettingsService.ResolveConnectionsRoot(StorageLocation.UserDirectory);
        BastionProfiles = new BastionLoginProfileStore(RootPath);
        SshMfaProfiles = CreateSshMfaProfileStore(RootPath);
        Directory.CreateDirectory(RootPath);
    }

    /// <summary>Absolute path to the top-level connections folder.</summary>
    public string RootPath { get; private set; }

    public BastionLoginProfileStore BastionProfiles { get; }

    internal SshMfaProfileStore SshMfaProfiles { get; private set; }

    private static SshMfaProfileStore CreateSshMfaProfileStore(string connectionsRoot) =>
        new(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(connectionsRoot)))
            ?? Path.GetFullPath(connectionsRoot));

    /// <summary>
    /// Fingerprint of the last stable tree read. Writes invalidate it: adopting the entire
    /// post-write directory would also claim unrelated external changes made during a write.
    /// A caller that immediately reloads the tree establishes a new fingerprint, allowing
    /// the watcher to skip its redundant reload. Null means the watcher must read again.
    /// </summary>
    public string? KnownSignature { get; private set; }

    private readonly object _ownWriteGate = new();
    private long _writeVersion;
    private int _ownWriteDepth;

    private T OwnWrite<T>(Func<T> write)
    {
        lock (_ownWriteGate)
        {
            _writeVersion++;
            _ownWriteDepth++;
            KnownSignature = null;
            try
            {
                return write();
            }
            finally
            {
                _ownWriteDepth--;
                KnownSignature = null;
            }
        }
    }

    private void OwnWrite(Action write) => OwnWrite(() =>
    {
        write();
        return true;
    });

    /// <summary>
    /// Runs several writes as one, so a sweep over every connection (re-encryption after a
    /// master-password change) leaves the fingerprint unknown until the next tree read.
    /// </summary>
    public void RunBatch(Action writes) => OwnWrite(writes);

    /// <summary>
    /// Hash of every file and folder under the root: relative path, size and last-write
    /// time for files, just the path for folders (their times change with any child).
    /// Cheap next to <see cref="ReadTree"/> — metadata only, nothing is opened.
    /// </summary>
    public string ComputeSignature() => HashSignature(ComputeSignatureEntries());

    private List<string> ComputeSignatureEntries()
    {
        var root = RootPath;
        var entries = new List<string>();
        if (!Directory.Exists(root))
            return entries;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
        {
            var relative = Path.GetRelativePath(root, info.FullName);
            entries.Add(info is FileInfo file
                ? $"{relative}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
                : $"{relative}|dir");
        }

        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    private static string HashSignature(List<string> entries)
    {
        if (entries.Count == 0)
            return "";

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in entries)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(entry));
            hash.AppendData("\n"u8);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Switches the store to a different root folder, creating it if needed.</summary>
    public void SetRoot(string newRoot)
    {
        lock (_ownWriteGate)
        {
            _writeVersion++;
            using var lease = SharedDataFile.Acquire(newRoot);
            RootPath = newRoot;
            Directory.CreateDirectory(RootPath);
            BastionProfiles.SetRoot(RootPath);
            SshMfaProfiles = CreateSshMfaProfileStore(RootPath);
            lock (_textCache)
                _textCache.Clear();
            KnownSignature = null;
        }
    }

    // --- Reading the tree ---

    /// <summary>Returns the full paths of immediate sub-folders, sorted by name.</summary>
    public IReadOnlyList<string> GetSubFolders(string folderPath) =>
        Directory.Exists(folderPath)
            ? Directory.GetDirectories(folderPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : Array.Empty<string>();

    /// <summary>Returns the full paths of connection files in a folder, sorted by name.</summary>
    public IReadOnlyList<string> GetConnectionFiles(string folderPath) =>
        Directory.Exists(folderPath)
            ? Directory.GetFiles(folderPath, "*" + FileExtension)
                .OrderBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : Array.Empty<string>();

    /// <summary>Returns the full paths of every connection file under the root, recursively.</summary>
    public IReadOnlyList<string> AllConnectionFiles() =>
        Directory.Exists(RootPath)
            ? Directory.GetFiles(RootPath, "*" + FileExtension, SearchOption.AllDirectories)
            : Array.Empty<string>();

    /// <summary>
    /// Rewrites a connection back to its existing file without renaming or moving it.
    /// Used by re-encryption sweeps that only change credentials.
    /// </summary>
    public void SaveInPlace(Connection connection, string filePath) =>
        OwnWrite(() => WriteInPlace(connection, filePath));

    private void WriteInPlace(Connection connection, string filePath)
    {
        using var lease = SharedDataFile.Acquire(RootPath);
        WriteInPlaceCore(connection, filePath);
    }

    private void WriteInPlaceCore(Connection connection, string filePath)
    {
        EnsureConnectionId(connection);
        var json = JsonSerializer.Serialize(connection, RemoteManagerJsonContext.Default.Connection);
        SharedDataFile.WriteAllTextAtomic(filePath, json);
        InvalidateTextCachePath(filePath);
    }

    private void InvalidateTextCachePath(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        lock (_textCache)
            _textCache.Remove(full);
    }

    private void InvalidateTextCacheSubtree(string folderPath)
    {
        var prefix = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        lock (_textCache)
        {
            List<string>? toRemove = null;
            foreach (var key in _textCache.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    (toRemove ??= []).Add(key);
            }

            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                    _textCache.Remove(key);
            }
        }
    }

    /// <summary>
    /// The stored password blobs, for validating the master password at startup.
    /// Deliberately not <see cref="Load"/>: that also resolves bastion profiles and
    /// rewrites files that are missing an id, which is wasted work moments before the
    /// tree loads every file anyway. Files with no blob in their text are never parsed.
    /// </summary>
    public IEnumerable<string> EnumerateStoredPasswordBlobs()
    {
        foreach (var profile in ReadSshMfaProfilesForUnlock())
            yield return profile.EncryptedCredential;

        foreach (var file in AllConnectionFiles())
        {
            Connection? connection;
            try
            {
                var json = File.ReadAllText(file);
                if (!json.Contains(MasterKeyService.BlobPrefix, StringComparison.Ordinal))
                    continue;

                connection = JsonSerializer.Deserialize(json, RemoteManagerJsonContext.Default.Connection);
            }
            catch
            {
                // Unreadable or malformed files are skipped, as the tree loader does.
                continue;
            }

            if (!string.IsNullOrEmpty(connection?.EncryptedPassword))
                yield return connection.EncryptedPassword;

            if (!string.IsNullOrEmpty(connection?.EncryptedPrivateKeyPassphrase))
                yield return connection.EncryptedPrivateKeyPassphrase;

            if (connection?.ScriptBindings is { Count: > 0 } bindings)
            {
                foreach (var binding in bindings)
                {
                    foreach (var param in binding.Params)
                    {
                        if (MasterKeyService.IsPasswordBlob(param.Value))
                            yield return param.Value;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Enumerates encrypted password blobs from an already-read tree snapshot so startup
    /// can validate the cached master key without scanning or parsing connection files twice.
    /// When <paramref name="preferredConnectionPath"/> is present, its blobs are yielded first
    /// so the single validation PBKDF2 also warms the key cache for the restored editor selection.
    /// </summary>
    public IEnumerable<string> EnumerateStoredPasswordBlobs(
        ConnectionFolderSnapshot snapshot,
        string? preferredConnectionPath = null)
    {
        string? normalizedPreferred = null;
        if (!string.IsNullOrWhiteSpace(preferredConnectionPath))
        {
            try { normalizedPreferred = Path.GetFullPath(preferredConnectionPath); }
            catch { normalizedPreferred = preferredConnectionPath; }
        }

        if (normalizedPreferred is not null
            && FindSnapshotConnection(snapshot, normalizedPreferred) is { } preferred)
        {
            foreach (var blob in EnumerateConnectionPasswordBlobs(preferred))
                yield return blob;
        }

        foreach (var profile in ReadSshMfaProfilesForUnlock())
            yield return profile.EncryptedCredential;

        foreach (var file in EnumerateSnapshotConnections(snapshot))
        {
            if (normalizedPreferred is not null
                && string.Equals(Path.GetFullPath(file.Path), normalizedPreferred, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var blob in EnumerateConnectionPasswordBlobs(file.Connection))
                yield return blob;
        }
    }

    private static Connection? FindSnapshotConnection(ConnectionFolderSnapshot folder, string fullPath)
    {
        foreach (var file in folder.Connections)
        {
            if (string.Equals(Path.GetFullPath(file.Path), fullPath, StringComparison.OrdinalIgnoreCase))
                return file.Connection;
        }

        foreach (var sub in folder.Folders)
        {
            if (FindSnapshotConnection(sub, fullPath) is { } match)
                return match;
        }

        return null;
    }

    private static IEnumerable<ConnectionFileSnapshot> EnumerateSnapshotConnections(ConnectionFolderSnapshot folder)
    {
        foreach (var file in folder.Connections)
            yield return file;

        foreach (var sub in folder.Folders)
        {
            foreach (var file in EnumerateSnapshotConnections(sub))
                yield return file;
        }
    }

    private static IEnumerable<string> EnumerateConnectionPasswordBlobs(Connection connection)
    {
        if (!string.IsNullOrEmpty(connection.EncryptedPassword))
            yield return connection.EncryptedPassword;

        if (!string.IsNullOrEmpty(connection.EncryptedPrivateKeyPassphrase))
            yield return connection.EncryptedPrivateKeyPassphrase;

        if (connection.ScriptBindings is { Count: > 0 } bindings)
        {
            foreach (var binding in bindings)
            {
                foreach (var param in binding.Params)
                {
                    if (MasterKeyService.IsPasswordBlob(param.Value))
                        yield return param.Value;
                }
            }
        }
    }

    public bool HasAnySshMfaProfiles()
    {
        try { return SshMfaProfiles.List().Count > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Treat an unreadable/corrupt profile directory as existing data so startup prompts Unlock rather than crashing.
            return true;
        }
    }

    private IReadOnlyList<SshMfaProfileStore.Profile> ReadSshMfaProfilesForUnlock()
    {
        try { return SshMfaProfiles.Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads the whole tree — every folder and every connection file — in one pass.
    /// Safe to call from a worker thread, and meant to be: doing this work inline meant
    /// a rebuild read and deserialized every connection on the UI thread, which is very
    /// visible once the folder lives on a network or file-synced drive.
    /// Unreadable files are skipped, exactly as loading them one at a time did.
    /// </summary>
    public ConnectionFolderSnapshot ReadTree()
    {
        // Fingerprint on both sides of the read: if something changed while it ran, the
        // snapshot may predate that change, so leave the fingerprint unknown and let the
        // watcher event for it reload again.
        long writeVersion;
        lock (_ownWriteGate)
            writeVersion = _writeVersion;
        var before = ComputeSignature();
        var snapshot = ReadFolder(RootPath);
        var after = ComputeSignature();
        lock (_ownWriteGate)
            KnownSignature = before == after && writeVersion == _writeVersion && _ownWriteDepth == 0
                ? after
                : null;
        PruneTextCache(snapshot);
        return snapshot;
    }

    /// <summary>Drops cached text for files the latest read no longer saw.</summary>
    private void PruneTextCache(ConnectionFolderSnapshot snapshot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(ConnectionFolderSnapshot folder)
        {
            foreach (var connection in folder.Connections)
                seen.Add(connection.Path);
            foreach (var child in folder.Folders)
                Collect(child);
        }

        Collect(snapshot);
        lock (_textCache)
        {
            foreach (var path in _textCache.Keys.Where(path => !seen.Contains(path)).ToList())
                _textCache.Remove(path);
        }
    }

    private ConnectionFolderSnapshot ReadFolder(string folderPath)
    {
        var folders = new List<ConnectionFolderSnapshot>();
        foreach (var directory in GetSubFolders(folderPath))
            folders.Add(ReadFolder(directory));

        var connections = new List<ConnectionFileSnapshot>();
        if (!Directory.Exists(folderPath))
            return new ConnectionFolderSnapshot(folderPath, folders, connections);

        // Enumerating FileInfo returns size and write time with the directory listing
        // itself, so deciding which files are unchanged costs no extra round-trip per file.
        var files = new DirectoryInfo(folderPath)
            .EnumerateFiles("*" + FileExtension)
            .OrderBy(file => Path.GetFileNameWithoutExtension(file.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                connections.Add(new ConnectionFileSnapshot(
                    file.FullName,
                    LoadFromText(file.FullName, ReadConnectionText(file))));
            }
            catch
            {
                // Unreadable or malformed file; leave it out of the tree.
            }
        }

        return new ConnectionFolderSnapshot(folderPath, folders, connections);
    }

    /// <summary>
    /// Text of each connection file as last read, keyed by path and stamped with the size
    /// and write time it had. Every tree action (rename, move, paste, save) rebuilds the
    /// whole tree synchronously so the new node can be selected at once; reading every file
    /// again for that made each click cost a full pass over the folder, which is very visible
    /// on a network or file-synced drive. Unchanged files now come from here, and only the
    /// changed ones are read. The text is cached, not the parsed object: every read still
    /// hands out fresh <see cref="Connection"/> instances, since editors mutate them.
    /// </summary>
    private readonly Dictionary<string, (long Length, long WriteTicks, string Text)> _textCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Connection files actually read from disk (cache misses), for the Debug MCP.</summary>
    internal long ConnectionFileReadsForDebug => Interlocked.Read(ref _connectionFileReads);

    private long _connectionFileReads;

    private string ReadConnectionText(FileInfo file)
    {
        var length = file.Length;
        var ticks = file.LastWriteTimeUtc.Ticks;
        lock (_textCache)
        {
            if (_textCache.TryGetValue(file.FullName, out var cached)
                && cached.Length == length
                && cached.WriteTicks == ticks)
            {
                return cached.Text;
            }
        }

        var text = File.ReadAllText(file.FullName);
        Interlocked.Increment(ref _connectionFileReads);
        lock (_textCache)
            _textCache[file.FullName] = (length, ticks, text);
        return text;
    }

    /// <summary>
    /// Loads a saved connection by its tree path ("vps/bwg", the form MCP tools and jump
    /// hosts use), or null when there is none. Paths that would leave the root are refused.
    /// </summary>
    public Connection? TryLoadByTreePath(string treePath)
    {
        var relative = treePath.Trim().Replace('\\', '/').Trim('/');
        if (relative.Length == 0)
            return null;
        if (relative.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
            relative = relative[..^FileExtension.Length];

        var file = Path.GetFullPath(Path.Combine(RootPath, relative.Replace('/', Path.DirectorySeparatorChar) + FileExtension));
        if (!IsSameOrInside(RootPath, file) || !File.Exists(file))
            return null;

        try
        {
            return Load(file);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Resolves the stable identity of a saved connection. Missing and duplicate
    /// identities fail without selecting another connection at an old path.</summary>
    public Connection? TryLoadById(string id) => FindById(id)?.Connection;

    public string? TryGetTreePathById(string id) => FindById(id) is { } found
        ? Path.GetRelativePath(RootPath, found.Path)[..^FileExtension.Length].Replace('\\', '/') : null;

    internal ConnectionFileSnapshot? FindById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        if (!Directory.Exists(RootPath))
            return null;
        ConnectionFileSnapshot? found = null;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        foreach (var file in new DirectoryInfo(RootPath).EnumerateFiles("*" + FileExtension, options))
        {
            Connection candidate;
            try
            {
                var text = ReadConnectionText(file);
                if (!text.Contains(id, StringComparison.OrdinalIgnoreCase))
                    continue;
                candidate = LoadFromText(file.FullName, text);
            }
            catch { continue; }
            if (!string.Equals(candidate.ConnectionId, id, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null)
                throw new InvalidOperationException($"Jump host identity '{id}' is ambiguous: multiple saved connections use it.");
            found = new ConnectionFileSnapshot(file.FullName, candidate);
        }
        return found;
    }

    /// <summary>Whether two connections would be written to disk as the same text.</summary>
    public static bool ContentEquals(Connection a, Connection b) =>
        JsonSerializer.Serialize(a, RemoteManagerJsonContext.Default.Connection)
        == JsonSerializer.Serialize(b, RemoteManagerJsonContext.Default.Connection);

    /// <summary>Loads a connection from a file.</summary>
    public Connection Load(string filePath) => LoadFromText(filePath, File.ReadAllText(filePath));

    private Connection LoadFromText(string filePath, string json)
    {
        var connection = JsonSerializer.Deserialize(json, RemoteManagerJsonContext.Default.Connection)
                         ?? new Connection();

        // Keep the in-memory name in sync with the file name, which is authoritative.
        connection.Name = Path.GetFileNameWithoutExtension(filePath);
        // Not an own-write for the fingerprint: this runs inside ReadTree, which
        // fingerprints the tree after reading it anyway.
        if (EnsureConnectionId(connection))
            WriteInPlace(connection, filePath);
        connection.BastionProfiles = BastionProfiles;
        connection.SshMfaProfiles = SshMfaProfiles;
        return connection;
    }

    // --- Mutating the tree ---

    /// <summary>
    /// Saves a connection into <paramref name="folderPath"/>. The file name is
    /// derived from <see cref="Connection.Name"/>. If <paramref name="previousFilePath"/>
    /// is given and differs from the new path, the old file is removed (rename).
    /// Returns the path the connection was written to.
    /// </summary>
    public string Save(Connection connection, string folderPath, string? previousFilePath = null) =>
        OwnWrite(() => SaveCore(connection, folderPath, previousFilePath));

    /// <summary>
    /// Saves an edit the caller has already applied to the connection the tree holds,
    /// back to the same file. When the tree was in sync before the write and the only
    /// change on disk afterwards is that one file, the post-write state is adopted as
    /// <see cref="KnownSignature"/>, so the watcher does not reload the whole tree for
    /// an auto-save. Any other difference — an external change landing during the
    /// write, or a rename — leaves the fingerprint unknown, exactly like <see cref="Save"/>.
    /// </summary>
    public string SaveEdit(Connection connection, string filePath)
    {
        var folderPath = Path.GetDirectoryName(filePath) ?? RootPath;
        lock (_ownWriteGate)
        {
            var known = KnownSignature;
            var before = known is null ? null : ComputeSignatureEntries();
            var savedPath = OwnWrite(() => SaveCore(connection, folderPath, filePath));
            if (before is null
                || HashSignature(before) != known
                || !PathsEqual(savedPath, filePath))
            {
                return savedPath;
            }

            var after = ComputeSignatureEntries();
            var ownEntry = Path.GetRelativePath(RootPath, savedPath) + "|";
            if (before.Except(after).Concat(after.Except(before))
                .All(entry => entry.StartsWith(ownEntry, StringComparison.Ordinal)))
            {
                KnownSignature = HashSignature(after);
                OwnEditsAdoptedForDebug++;
            }

            return savedPath;
        }
    }

    /// <summary>
    /// Saves several in-place connection edits in one batch, preserving each file's path.
    /// Adopts the post-write fingerprint when the tree was in sync beforehand and only the
    /// written files changed on disk, so the watcher skips a redundant full-tree reload.
    /// </summary>
    public int SaveEdits(IReadOnlyList<(Connection Connection, string FilePath)> edits)
    {
        if (edits.Count == 0)
            return 0;

        lock (_ownWriteGate)
        {
            var known = KnownSignature;
            var before = known is null ? null : ComputeSignatureEntries();
            var savedRelativePaths = new HashSet<string>(StringComparer.Ordinal);
            var savedCount = 0;

            OwnWrite(() =>
            {
                using var lease = SharedDataFile.Acquire(RootPath);
                foreach (var (connection, filePath) in edits)
                {
                    WriteInPlaceCore(connection, filePath);
                    savedRelativePaths.Add(Path.GetRelativePath(RootPath, filePath));
                    savedCount++;
                }
            });

            if (before is null || HashSignature(before) != known)
                return savedCount;

            var after = ComputeSignatureEntries();
            if (before.Except(after).Concat(after.Except(before))
                .All(entry =>
                {
                    var sep = entry.IndexOf('|');
                    return sep >= 0 && savedRelativePaths.Contains(entry[..sep]);
                }))
            {
                KnownSignature = HashSignature(after);
                OwnEditsAdoptedForDebug++;
            }

            return savedCount;
        }
    }

    /// <summary>Debug MCP only: <see cref="SaveEdit"/> calls whose write was adopted
    /// without leaving the watcher a reload to do.</summary>
    internal long OwnEditsAdoptedForDebug { get; private set; }

    private string SaveCore(Connection connection, string folderPath, string? previousFilePath)
    {
        using var lease = SharedDataFile.Acquire(RootPath);
        Directory.CreateDirectory(folderPath);
        EnsureConnectionId(connection);

        var targetName = SanitizeName(connection.Name);
        var targetPath = Path.Combine(folderPath, targetName + FileExtension);

        // If renaming to a name that collides with a different existing file, disambiguate.
        if (!PathsEqual(targetPath, previousFilePath) && File.Exists(targetPath))
            targetPath = UniqueFilePath(folderPath, targetName);

        connection.Name = Path.GetFileNameWithoutExtension(targetPath);

        var json = JsonSerializer.Serialize(connection, RemoteManagerJsonContext.Default.Connection);
        SharedDataFile.WriteAllTextAtomic(targetPath, json);
        InvalidateTextCachePath(targetPath);

        if (!string.IsNullOrEmpty(previousFilePath)
            && !PathsEqual(targetPath, previousFilePath)
            && File.Exists(previousFilePath))
        {
            File.Delete(previousFilePath);
            InvalidateTextCachePath(previousFilePath);
        }

        return targetPath;
    }

    /// <summary>Moves a connection file to the Recycle Bin, so the delete can be undone.</summary>
    public void DeleteFile(string filePath)
    {
        OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            if (File.Exists(filePath))
            {
                RecycleBin.Send(filePath);
                InvalidateTextCachePath(filePath);
            }
        });
    }

    /// <summary>Moves a folder and everything under it to the Recycle Bin.</summary>
    public void DeleteFolder(string folderPath)
    {
        OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            if (Directory.Exists(folderPath))
            {
                RecycleBin.Send(folderPath);
                InvalidateTextCacheSubtree(folderPath);
            }
        });
    }

    /// <summary>Creates a new sub-folder with a unique name; returns its path.</summary>
    public string CreateFolder(string parentPath, string desiredName)
    {
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            Directory.CreateDirectory(parentPath);
            var path = UniqueFolderPath(parentPath, SanitizeName(desiredName));
            Directory.CreateDirectory(path);
            return path;
        });
    }

    /// <summary>Renames a folder; returns the new path.</summary>
    public string RenameFolder(string folderPath, string newName)
    {
        var normalizedFolder = Path.TrimEndingDirectorySeparator(folderPath);
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            var parent = Path.GetDirectoryName(normalizedFolder)!;
            var target = Path.Combine(parent, SanitizeName(newName));
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(normalizedFolder), StringComparison.Ordinal))
                return normalizedFolder;

            if (PathsEqual(target, normalizedFolder))
            {
                // Directory.Move rejects paths differing only by case on Windows.
                // Use a sibling on the same volume, restoring the source if step two fails.
                var temporary = Path.Combine(parent, ".jrm-rename-" + Guid.NewGuid().ToString("N"));
                Directory.Move(normalizedFolder, temporary);
                try { Directory.Move(temporary, target); }
                catch
                {
                    Directory.Move(temporary, normalizedFolder);
                    throw;
                }
                InvalidateTextCacheSubtree(normalizedFolder);
                return target;
            }

            if (Directory.Exists(target))
                target = UniqueFolderPath(parent, SanitizeName(newName));

            Directory.Move(normalizedFolder, target);
            InvalidateTextCacheSubtree(normalizedFolder);
            return target;
        });
    }

    // --- Copy / move (for clipboard operations) ---

    /// <summary>Copies a connection file into a folder, giving it a unique name. Returns the new path.</summary>
    public string CopyFileInto(string filePath, string targetFolder, bool includeSshScriptBindings = true)
    {
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            Directory.CreateDirectory(targetFolder);
            var baseName = Path.GetFileNameWithoutExtension(filePath);
            var target = UniqueFilePath(targetFolder, baseName);
            CopyConnectionFile(filePath, target, includeSshScriptBindings);
            InvalidateTextCachePath(target);
            return target;
        });
    }

    /// <summary>
    /// Moves a connection file into a folder. If the destination folder is the
    /// same as the source folder this is a no-op and the original path is returned.
    /// Returns the resulting path.
    /// </summary>
    public string MoveFileInto(string filePath, string targetFolder)
    {
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            var sourceFolder = Path.GetDirectoryName(filePath);
            if (PathsEqual(sourceFolder, targetFolder))
                return filePath;

            Directory.CreateDirectory(targetFolder);
            var baseName = Path.GetFileNameWithoutExtension(filePath);
            var target = UniqueFilePath(targetFolder, baseName);
            File.Move(filePath, target);
            InvalidateTextCachePath(filePath);
            InvalidateTextCachePath(target);
            return target;
        });
    }

    /// <summary>Recursively copies a folder into a parent folder, with a unique name. Returns the new path.</summary>
    public string CopyFolderInto(string folderPath, string targetParent, bool includeSshScriptBindings = true)
    {
        if (IsSameOrInside(folderPath, targetParent))
            throw new IOException("Cannot copy a folder into itself or a descendant.");
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            Directory.CreateDirectory(targetParent);
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath));
            var target = UniqueFolderPath(targetParent, name);
            CopyDirectory(folderPath, target, includeSshScriptBindings);
            return target;
        });
    }

    /// <summary>
    /// Moves a folder into a parent folder. No-op if the parent is unchanged.
    /// Returns the resulting path.
    /// </summary>
    public string MoveFolderInto(string folderPath, string targetParent)
    {
        if (IsSameOrInside(folderPath, targetParent))
            throw new IOException("Cannot move a folder into itself or a descendant.");
        var normalizedFolder = Path.TrimEndingDirectorySeparator(folderPath);
        return OwnWrite(() =>
        {
            using var lease = SharedDataFile.Acquire(RootPath);
            var currentParent = Path.GetDirectoryName(normalizedFolder);
            if (PathsEqual(currentParent, targetParent))
                return normalizedFolder;

            Directory.CreateDirectory(targetParent);
            var name = Path.GetFileName(normalizedFolder);
            var target = UniqueFolderPath(targetParent, name);
            Directory.Move(normalizedFolder, target);
            InvalidateTextCacheSubtree(normalizedFolder);
            return target;
        });
    }

    /// <summary>
    /// True if <paramref name="candidate"/> is <paramref name="folder"/> itself or
    /// nested inside it. Used to stop a folder being pasted into its own subtree.
    /// </summary>
    public static bool IsSameOrInside(string folder, string candidate)
    {
        var a = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        var b = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar);

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        return b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void CopyDirectory(
        string sourceDir,
        string destDir,
        bool includeSshScriptBindings)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var target = Path.Combine(destDir, Path.GetFileName(file));
            if (string.Equals(Path.GetExtension(target), FileExtension, StringComparison.OrdinalIgnoreCase))
                CopyConnectionFile(file, target, includeSshScriptBindings);
            else
                SharedDataFile.CopyAtomic(file, target);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(
                dir,
                Path.Combine(destDir, Path.GetFileName(dir)),
                includeSshScriptBindings);
    }

    private void CopyConnectionFile(
        string sourcePath,
        string targetPath,
        bool includeSshScriptBindings)
    {
        // Loading first also persists an id into a legacy source file. Storage-location
        // migration can then copy that same id, while an ordinary duplicate replaces it.
        var connection = Load(sourcePath);
        connection.Name = Path.GetFileNameWithoutExtension(targetPath);
        connection.ConnectionId = NewConnectionId();

        if (!includeSshScriptBindings && connection.IsSsh)
            connection.ScriptBindings.Clear();

        SaveInPlace(connection, targetPath);
    }

    // --- Helpers ---

    private static bool PathsEqual(string? a, string? b) =>
        string.Equals(
            a is null ? null : Path.GetFullPath(a),
            b is null ? null : Path.GetFullPath(b),
            StringComparison.OrdinalIgnoreCase);

    private static bool EnsureConnectionId(Connection connection)
    {
        if (Guid.TryParse(connection.ConnectionId, out _))
            return false;

        connection.ConnectionId = NewConnectionId();
        return true;
    }

    private static string NewConnectionId() => Guid.NewGuid().ToString("D");

    private string UniqueFilePath(string folderPath, string baseName)
    {
        var candidate = Path.Combine(folderPath, baseName + FileExtension);
        var i = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(folderPath, $"{baseName} ({i++}){FileExtension}");
        return candidate;
    }

    private static string UniqueFolderPath(string parentPath, string baseName)
    {
        var candidate = Path.Combine(parentPath, baseName);
        var i = 2;
        while (Directory.Exists(candidate))
            candidate = Path.Combine(parentPath, $"{baseName} ({i++})");
        return candidate;
    }

    /// <summary>
    /// The invalid set is fixed, so hoist the membership test into a lookup instead of
    /// scanning the 41-element array for every character of every name. Every rename,
    /// save, copy and folder operation runs through here.
    /// </summary>
    private static readonly SearchValues<char> InvalidFileNameChars =
        SearchValues.Create(Path.GetInvalidFileNameChars());

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Strips characters that are invalid in Windows file names and neutralizes
    /// trailing dots/spaces, dot segments, and reserved device names.</summary>
    public static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Unnamed";

        string cleaned;
        // Most names are already clean, so avoid building a new string for them.
        if (!name.AsSpan().ContainsAny(InvalidFileNameChars))
        {
            cleaned = name.Trim();
        }
        else
        {
            var buffer = new char[name.Length];
            for (var i = 0; i < name.Length; i++)
                buffer[i] = InvalidFileNameChars.Contains(name[i]) ? '_' : name[i];

            cleaned = new string(buffer).Trim();
        }

        // Windows file APIs silently strip trailing dots and spaces, and "." / ".."
        // would traverse directories.
        cleaned = cleaned.TrimEnd('.', ' ');
        if (cleaned.Length == 0)
            return "Unnamed";

        return EscapeWindowsDeviceName(cleaned);
    }

    internal static string EscapeWindowsDeviceName(string name)
    {
        var dotIndex = name.IndexOf('.');
        var stem = dotIndex >= 0 ? name[..dotIndex] : name;
        return WindowsReservedDeviceNames.Contains(stem.TrimEnd(' ')) ? "_" + name : name;
    }
}
