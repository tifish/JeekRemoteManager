using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

[Collection("MasterKeyStatic")]
public sealed class MasterKeyCacheAndLazyBastionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jrm-lazy-tests-" + Guid.NewGuid().ToString("N"));
    private readonly MasterKeyService? _previousMaster;
    private readonly string _previousCachePath;

    public MasterKeyCacheAndLazyBastionTests()
    {
        _previousMaster = MasterKeyService.Current;
        _previousCachePath = MasterKeyService.CachePath;
        MasterKeyService.CachePath = Path.Combine(_root, "master-password.bin");
    }

    public void Dispose()
    {
        MasterKeyService.Current = _previousMaster;
        MasterKeyService.CachePath = _previousCachePath;
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void MasterKeyService_lru_cache_evicts_least_recently_used_without_clearing_working_set()
    {
        Assert.True(MasterKeyService.DefaultMaxCachedBlobKeys >= 4096);

        var master = new MasterKeyService(maxCachedBlobKeys: 3);
        master.SetPassword("test-master-password");

        // EncryptPassword creates fresh random salts and deliberately skips the decryption cache.
        var blobA = master.EncryptPassword("alpha");
        var blobB = master.EncryptPassword("beta");
        var blobC = master.EncryptPassword("gamma");
        var blobD = master.EncryptPassword("delta");
        Assert.Equal(0, master.BlobKeyDerivationsForDebug);

        Assert.True(master.TryDecryptPassword(blobA, out var a) && a == "alpha");
        Assert.True(master.TryDecryptPassword(blobB, out var b) && b == "beta");
        Assert.True(master.TryDecryptPassword(blobC, out var c) && c == "gamma");
        Assert.Equal(3, master.BlobKeyDerivationsForDebug);
        Assert.Equal(3, master.CachedBlobKeyCountForDebug);

        // Touch A so B becomes least-recently-used.
        Assert.True(master.TryDecryptPassword(blobA, out var a2) && a2 == "alpha");
        Assert.Equal(3, master.BlobKeyDerivationsForDebug);

        // Inserting D evicts only B; A and C stay hot.
        Assert.True(master.TryDecryptPassword(blobD, out var d) && d == "delta");
        Assert.Equal(4, master.BlobKeyDerivationsForDebug);
        Assert.Equal(3, master.CachedBlobKeyCountForDebug);

        Assert.True(master.TryDecryptPassword(blobA, out _));
        Assert.True(master.TryDecryptPassword(blobC, out _));
        Assert.Equal(4, master.BlobKeyDerivationsForDebug);

        // B was evicted, so decrypting it requires a fresh derivation.
        Assert.True(master.TryDecryptPassword(blobB, out var b2) && b2 == "beta");
        Assert.Equal(5, master.BlobKeyDerivationsForDebug);

        master.Lock();
        Assert.Equal(0, master.CachedBlobKeyCountForDebug);
    }

    [Fact]
    public void ReadTree_does_not_decrypt_passwords_and_resolves_bastion_profiles_lazily()
    {
        var master = new MasterKeyService();
        master.SetPassword("test-master-password");
        MasterKeyService.Current = master;

        var store = new ConnectionStore(_root);
        for (var i = 0; i < 6; i++)
        {
            store.Save(new Connection
            {
                Name = $"ssh-{i}",
                Type = ConnectionType.Ssh,
                Host = $"10.0.0.{i + 1}",
                Port = 22,
                Username = "admin",
                EncryptedPassword = master.EncryptPassword($"pw-{i}"),
                LoginCommands = i == 0 ? "#template 1\n#select {{name}}" : "echo hi",
            }, _root);
        }

        // Save a bastion template matching ssh-0 without using ReadTree.
        var templateProbe = store.Load(Path.Combine(_root, "ssh-0.json"));
        var profileId = store.BastionProfiles.AutomaticProfileId(templateProbe);
        store.BastionProfiles.Save(new BastionLoginProfile
        {
            Id = profileId,
            EndpointLabel = "admin@10.0.0.1:22",
            Segments = ["#input", "", "", ""],
        });

        // Fresh MasterKeyService with empty cache simulates cold startup.
        var coldMaster = new MasterKeyService();
        coldMaster.SetPassword("test-master-password");
        MasterKeyService.Current = coldMaster;

        var snapshot = store.ReadTree();
        Assert.Equal(6, snapshot.Connections.Count);
        Assert.Equal(0, coldMaster.BlobKeyDerivationsForDebug);

        // Plain login commands without #template do not force bastion resolution.
        var plain = snapshot.Connections.Single(c => c.Connection.Name == "ssh-1").Connection;
        Assert.True(plain.TryResolveLoginCommands(out var plainCmds, out _));
        Assert.Equal("echo hi", plainCmds);
        Assert.Equal(0, coldMaster.BlobKeyDerivationsForDebug);

        // Connection referencing #template resolves its bastion profile lazily on demand.
        var templated = snapshot.Connections.Single(c => c.Connection.Name == "ssh-0").Connection;
        Assert.True(templated.TryResolveLoginCommands(out var resolvedCmds, out _));
        Assert.Contains("#input", resolvedCmds, StringComparison.Ordinal);
        Assert.Contains("#select ssh-0", resolvedCmds, StringComparison.Ordinal);
        Assert.Equal(1, coldMaster.BlobKeyDerivationsForDebug);
        Assert.NotNull(templated.ResolvedBastionProfile);
        Assert.Equal(profileId, templated.ResolvedBastionProfile!.Id);
    }

    [Fact]
    public void MasterKeyService_and_PasswordProtector_handle_empty_and_locked_state()
    {
        Assert.Equal("", MasterKeyService.EncryptWithPassword("pw", ""));

        MasterKeyService.Current = null;
        Assert.Equal("", PasswordProtector.Encrypt("secret"));
    }
}
