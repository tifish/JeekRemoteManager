using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class ConnectionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jrm-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ConnectionStore _store;

    public ConnectionStoreTests() => _store = new ConnectionStore(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private static IEnumerable<ConnectionFileSnapshot> All(ConnectionFolderSnapshot folder) =>
        folder.Connections.Concat(folder.Folders.SelectMany(All));

    [Fact]
    public void Copying_or_moving_a_folder_into_a_descendant_fails_before_creating_anything()
    {
        var source = _store.CreateFolder(_root, "source");
        var descendant = Path.Combine(source, "child");
        Assert.Throws<IOException>(() => _store.CopyFolderInto(source, descendant));
        Assert.Throws<IOException>(() => _store.MoveFolderInto(source, descendant));
        Assert.False(Directory.Exists(descendant));
    }

    [Fact]
    public void Folder_case_only_renames_change_the_disk_name_and_preserve_contents()
    {
        var folder = _store.CreateFolder(_root, "group");
        var connection = new Connection { Name = "child", Host = "child.invalid" };
        _store.Save(connection, folder);
        _store.ReadTree();

        foreach (var name in new[] { "GROUP", "Group", "group" })
        {
            folder = _store.RenameFolder(folder, name);

            Assert.Equal(Path.Combine(_root, name), folder);
            Assert.Equal(name, Path.GetFileName(Assert.Single(Directory.GetDirectories(_root))));
            Assert.Null(_store.KnownSignature);
            var child = Assert.Single(All(_store.ReadTree()));
            Assert.Equal(connection.ConnectionId, child.Connection.ConnectionId);
            Assert.Equal("child.invalid", child.Connection.Host);
        }
    }

    [Fact]
    public void Folder_rename_keeps_same_name_and_disambiguates_a_different_existing_folder()
    {
        var source = _store.CreateFolder(_root, "source");
        var target = _store.CreateFolder(_root, "target");
        File.WriteAllText(Path.Combine(source, "source.txt"), "source");
        File.WriteAllText(Path.Combine(target, "target.txt"), "target");

        Assert.Equal(source, _store.RenameFolder(source, "source"));
        var renamed = _store.RenameFolder(source, "TARGET");

        Assert.False(string.Equals(renamed, target, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("source", File.ReadAllText(Path.Combine(renamed, "source.txt")));
        Assert.Equal("target", File.ReadAllText(Path.Combine(target, "target.txt")));
        Assert.Equal(2, Directory.GetDirectories(_root).Length);
    }

    [Fact]
    public void Connection_case_only_rename_changes_the_disk_name_and_preserves_identity()
    {
        var connection = new Connection { Name = "server", Host = "server.invalid" };
        var path = _store.Save(connection, _root);
        connection.Name = "SERVER";

        var renamed = _store.Save(connection, _root, path);

        Assert.Equal(Path.Combine(_root, "SERVER.json"), renamed);
        Assert.Equal("SERVER.json", Path.GetFileName(Assert.Single(Directory.GetFiles(_root, "*.json"))));
        var loaded = Assert.Single(All(_store.ReadTree())).Connection;
        Assert.Equal("SERVER", loaded.Name);
        Assert.Equal(connection.ConnectionId, loaded.ConnectionId);
    }

    [Fact]
    public void Only_a_tree_read_confirms_the_state_after_own_writes()
    {
        _store.ReadTree();
        var folder = _store.CreateFolder(_root, "group");
        _store.Save(new Connection { Name = "a", Host = "a.invalid" }, folder);

        Assert.Null(_store.KnownSignature);
        _store.ReadTree();
        Assert.NotNull(_store.KnownSignature);
        Assert.Equal(_store.ComputeSignature(), _store.KnownSignature);
    }

    [Fact]
    public void An_in_place_edit_is_adopted_without_a_tree_read()
    {
        var path = _store.Save(new Connection { Name = "own", Host = "a.invalid" }, _root);
        _store.ReadTree();

        _store.SaveEdit(new Connection { Name = "own", Host = "b.invalid" }, path);

        Assert.Equal(_store.ComputeSignature(), _store.KnownSignature);
    }

    [Fact]
    public void An_edit_that_renames_its_file_is_not_adopted()
    {
        var path = _store.Save(new Connection { Name = "own", Host = "a.invalid" }, _root);
        _store.ReadTree();

        _store.SaveEdit(new Connection { Name = "renamed", Host = "a.invalid" }, path);

        Assert.Null(_store.KnownSignature);
    }

    [Fact]
    public void An_external_change_before_an_in_place_edit_is_not_claimed()
    {
        var path = _store.Save(new Connection { Name = "own", Host = "a.invalid" }, _root);
        _store.ReadTree();
        File.WriteAllText(Path.Combine(_root, "external.json"), "{\"Host\":\"x\"}");

        _store.SaveEdit(new Connection { Name = "own", Host = "b.invalid" }, path);

        Assert.Null(_store.KnownSignature);
    }

    [Fact]
    public void An_external_change_before_an_own_write_is_not_claimed()
    {
        _store.ReadTree();
        File.WriteAllText(Path.Combine(_root, "external.json"), "{\"Host\":\"x\"}");

        _store.Save(new Connection { Name = "own", Host = "own.invalid" }, _root);

        // Unknown, so the watcher reloads and shows the external file.
        Assert.Null(_store.KnownSignature);
    }

    [Fact]
    public void External_changes_during_a_batch_are_not_claimed_by_its_own_writes()
    {
        var path = _store.Save(new Connection { Name = "own", Host = "a.invalid" }, _root);
        _store.ReadTree();
        _store.RunBatch(() =>
        {
            _store.SaveInPlace(new Connection { Name = "own", Host = "b.invalid" }, path);
            // An independent writer lands between two writes in a master-password sweep.
            Task.Run(() => File.WriteAllText(Path.Combine(_root, "external.json"),
                "{\"ConnectionId\":\"11111111-1111-1111-1111-111111111111\",\"Host\":\"outside.invalid\"}"))
                .GetAwaiter().GetResult();
            _store.SaveInPlace(new Connection { Name = "own", Host = "c.invalid" }, path);
        });

        Assert.Null(_store.KnownSignature);
        Assert.Contains(All(_store.ReadTree()), file => file.Connection.Host == "outside.invalid");
        Assert.Equal(_store.ComputeSignature(), _store.KnownSignature);
    }

    [Fact]
    public void Repeat_reads_reuse_unchanged_files()
    {
        for (var i = 0; i < 4; i++)
            _store.Save(new Connection { Name = $"c{i}", Host = $"h{i}.invalid" }, _root);

        var reads = _store.ConnectionFileReadsForDebug;
        var first = _store.ReadTree();
        Assert.Equal(4, _store.ConnectionFileReadsForDebug - reads);

        reads = _store.ConnectionFileReadsForDebug;
        var second = _store.ReadTree();
        Assert.Equal(0, _store.ConnectionFileReadsForDebug - reads);
        Assert.NotSame(All(first).First().Connection, All(second).First().Connection);

        var path = All(second).Single(c => c.Connection.Name == "c1").Path;
        File.WriteAllText(path, File.ReadAllText(path).Replace("h1.invalid", "changed.invalid"));
        reads = _store.ConnectionFileReadsForDebug;
        var third = _store.ReadTree();
        Assert.Equal(1, _store.ConnectionFileReadsForDebug - reads);
        Assert.Equal("changed.invalid", All(third).Single(c => c.Connection.Name == "c1").Connection.Host);
    }

    [Fact]
    public void Tree_path_lookup_stays_inside_the_root()
    {
        var folder = _store.CreateFolder(_root, "vps");
        _store.Save(new Connection { Name = "bwg", Host = "bwg.invalid" }, folder);
        var outsideFile = Path.Combine(Path.GetDirectoryName(_root)!, "outside-" + Path.GetFileName(_root) + ".json");
        File.WriteAllText(outsideFile, "{}");
        try
        {
            Assert.Equal("bwg.invalid", _store.TryLoadByTreePath("vps/bwg")?.Host);
            Assert.Equal("bwg.invalid", _store.TryLoadByTreePath("vps\\bwg.json")?.Host);
            Assert.Null(_store.TryLoadByTreePath("vps/missing"));
            Assert.Null(_store.TryLoadByTreePath("../outside-" + Path.GetFileName(_root)));
        }
        finally
        {
            try { File.Delete(outsideFile); } catch { /* ignore */ }
        }
    }

    [Theory]
    [InlineData(".", "Unnamed")]
    [InlineData("..", "Unnamed")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("name. ", "name")]
    [InlineData("normal-server", "normal-server")]
    public void Connection_store_sanitize_name_blocks_reserved_and_dot_names(string raw, string expected) =>
        Assert.Equal(expected, ConnectionStore.SanitizeName(raw));

    [Fact]
    public void Connection_store_enumerates_passphrases_and_script_secret_blobs()
    {
        var root = _root;
        var store = _store;
        var pw = MasterKeyService.EncryptWithPassword("pw", "login-secret");
        var pp = MasterKeyService.EncryptWithPassword("pw", "key-passphrase");
        var sp = MasterKeyService.EncryptWithPassword("pw", "script-secret");

        store.Save(new Connection
        {
            Name = "srv",
            EncryptedPassword = pw,
            EncryptedPrivateKeyPassphrase = pp,
            ScriptBindings =
            [
                new ConnectionScriptBinding
                {
                    Name = "demo",
                    Params =
                    [
                        new ConnectionScriptParameterValue { Name = "PLAIN", Value = "hello" },
                        new ConnectionScriptParameterValue { Name = "TOKEN", Value = sp },
                    ],
                },
            ],
        }, root);

        var blobs = store.EnumerateStoredPasswordBlobs().ToHashSet(StringComparer.Ordinal);
        Assert.Contains(pw, blobs);
        Assert.Contains(pp, blobs);
        Assert.Contains(sp, blobs);
        Assert.DoesNotContain("hello", blobs);
    }

    [Fact]
    public void FinalShellImporter_imports_nested_folders_trims_hosts_and_skips_blank_hosts()
    {
        var root = _root;
        var connDir = Path.Combine(root, "finalshell");
        var storeDir = Path.Combine(root, "store");
        Directory.CreateDirectory(Path.Combine(connDir, "grp1", "sub1"));
        File.WriteAllText(
            Path.Combine(connDir, "root_connect_config.json"),
            """{"conection_type":100,"name":"RootBox","host":"10.0.0.1","port":22,"user_name":"root"}""");
        File.WriteAllText(Path.Combine(connDir, "grp1", "folder.json"), """{"name":"Prod"}""");
        File.WriteAllText(Path.Combine(connDir, "grp1", "sub1", "folder.json"), """{"name":"EU"}""");
        File.WriteAllText(
            Path.Combine(connDir, "grp1", "sub1", "eu_connect_config.json"),
            """{"conection_type":100,"name":"EuBox","host":"10.0.0.2","port":22,"user_name":"ubuntu"}""");

        File.WriteAllText(Path.Combine(connDir, "blank_connect_config.json"),
            """{"conection_type":100,"host":"   ","port":22,"user_name":"root","name":"empty"}""");
        File.WriteAllText(Path.Combine(connDir, "valid_connect_config.json"),
            """{"conection_type":100,"host":"  10.0.0.5  ","port":22,"user_name":"root","name":"valid"}""");

        var store = new ConnectionStore(storeDir);
        var result = new FinalShellImporter(store).Import(connDir);
        Assert.Equal(3, result.Imported);
        Assert.Equal(1, result.Skipped);
        Assert.Equal("10.0.0.5", store.TryLoadByTreePath("valid")?.Host);
        Assert.Equal(2, result.Folders);
        Assert.True(File.Exists(Path.Combine(storeDir, "RootBox" + ConnectionStore.FileExtension)));
        Assert.True(File.Exists(Path.Combine(storeDir, "Prod", "EU", "EuBox" + ConnectionStore.FileExtension)));
    }

    [Fact]
    public void Connection_store_handles_trailing_slash_rename_invalidates_text_cache_and_guards_corrupt_mfa()
    {
        var root = _root;
        var connectionsRoot = Path.Combine(root, "Connections");
        var store = new ConnectionStore(connectionsRoot);
        var folder = store.CreateFolder(connectionsRoot, "team");
        var renamed = store.RenameFolder(folder + Path.DirectorySeparatorChar, "team-renamed");
        Assert.Equal("team-renamed", Path.GetFileName(renamed));
        Assert.True(Directory.Exists(renamed));

        var conn = new Connection { Type = ConnectionType.Ssh, Name = "srv", Host = "10.0.0.1", Port = 22, Username = "root" };
        var saved = store.Save(conn, renamed);
        // Warm cache via FindById, then overwrite with same byte length and verify cache does not return stale host.
        Assert.Equal("10.0.0.1", store.TryLoadById(conn.ConnectionId)?.Host);
        conn.Host = "10.0.0.2";
        store.SaveInPlace(conn, saved);
        Assert.Equal("10.0.0.2", store.TryLoadById(conn.ConnectionId)?.Host);

        var mfaDir = Path.Combine(root, "SshMfaProfiles");
        Directory.CreateDirectory(mfaDir);
        File.WriteAllText(Path.Combine(mfaDir, "broken.json"), "{ not valid json");
        Assert.True(store.HasAnySshMfaProfiles());
    }
}
