using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public sealed class SshLoginTests
{
    [Fact]
    public void Login_command_sequence_validates_reuse_order_and_requires_select_argument()
    {
        Assert.Empty(LoginCommandSequence.Validate("#reuse-enter\n1\n#reuse-leave\nexit"));
        Assert.NotEmpty(LoginCommandSequence.Validate("#reuse-leave\nexit\n#reuse-enter\n1"));
        var errors = LoginCommandSequence.Validate("#select\n");
        Assert.Contains(errors, e => e.Contains("#select", StringComparison.Ordinal));
    }

    [Fact]
    public void Login_key_sequence_rejects_non_ascii_letters()
    {
        Assert.True(LoginKeySequence.TryParse("Ctrl+c", out var sequence, out var error));
        Assert.Equal("\u0003", sequence);
        Assert.Equal("", error);
        Assert.False(LoginKeySequence.TryParse("Ctrl+中", out _, out _));
        Assert.False(LoginKeySequence.TryParse("Alt+中", out _, out _));
    }

    [Fact]
    public void PublicKeyInstaller_ensures_trailing_newline_before_appending()
    {
        var payload = PublicKeyInstaller.BuildTerminalPayload("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITest user@host");
        Assert.Contains("tail -c 1 \"$HOME/.ssh/authorized_keys\"", payload, StringComparison.Ordinal);
        Assert.Contains("printf '\\n' >> \"$HOME/.ssh/authorized_keys\"", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void BastionLanding_detects_traditional_chinese_auth_prompts()
    {
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("請輸入二次驗證碼：\n驗證碼："));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("請輸入動態口令:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("密碼："));
    }

    [Fact]
    public void Bastion_landing_does_not_misclassify_shell_prompts_containing_auth_words()
    {
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("root@2fa-gateway:~# "));
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("user@otp-server:~$ "));
        Assert.Equal(BastionLandingKind.Shell, BastionLanding.Classify("user@footpath:~$ "));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("2nd Password:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("Enter OTP code:"));
        Assert.Equal(BastionLandingKind.AuthPrompt, BastionLanding.Classify("Enter 2FA token:"));
    }

    [Fact]
    public void BastionLoginProfileStore_backs_up_corrupted_file_on_reload()
    {
        using var temp = new TestDirectory();
        var root = temp.Path;
        var connectionsDir = Path.Combine(root, "Connections");
        Directory.CreateDirectory(connectionsDir);
        var templatePath = Path.Combine(root, "bastion-login-templates.json");
        File.WriteAllText(templatePath, "{ invalid json");

        var store = new BastionLoginProfileStore(connectionsDir);
        Assert.Empty(store.Profiles);
        Assert.True(File.Exists(templatePath + ".bak"));
        Assert.Equal("{ invalid json", File.ReadAllText(templatePath + ".bak"));
    }
}
