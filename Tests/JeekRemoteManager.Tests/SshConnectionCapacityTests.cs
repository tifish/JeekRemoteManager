using System.Security.Cryptography;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class SshConnectionCapacityTests
{
    [Fact]
    public void Build_sets_raised_safe_max_sessions_ceiling_and_shorter_shell_open_timeout()
    {
        var keyPath = Path.Combine(Path.GetTempPath(), $"jrm-max-sessions-test-{Guid.NewGuid():N}.pem");
        try
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(keyPath, ecdsa.ExportECPrivateKeyPem());

            var info = SshConnectionFactory.Build(new Connection
            {
                Name = "capacity-test",
                Host = "example.invalid",
                Port = 22,
                Username = "tester",
                PrivateKeyPath = keyPath,
            });

            Assert.Equal(SshConnectionFactory.MaxSessionsPerTransport, info.MaxSessions);
            Assert.True(info.MaxSessions >= 100);
            Assert.Equal(5, SharedSshClient.ShellOpenTimeoutSeconds);
        }
        finally
        {
            try { File.Delete(keyPath); } catch { /* ignore */ }
        }
    }
}
