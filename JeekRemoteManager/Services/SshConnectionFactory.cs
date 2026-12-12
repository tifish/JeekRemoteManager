using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using JeekRemoteManager.Models;
using JeekTools;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using SshNet.Agent;
using ZLogger;

namespace JeekRemoteManager.Services;

/// <summary>
/// Builds an SSH.NET <see cref="ConnectionInfo"/> from a <see cref="Connection"/>,
/// authenticating programmatically with the master-password-decrypted credentials
/// so the user never has to type a password. A configured TOTP answers a matching
/// keyboard-interactive challenge automatically. Other prompts go to the caller's GUI. Shared by
/// the interactive terminal and the non-interactive script runner so both use
/// one auth path.
/// </summary>
public static class SshConnectionFactory
{
    /// <summary>
    /// Client-side session channel ceiling passed to SSH.NET's <see cref="ConnectionInfo.MaxSessions"/>.
    /// SSH.NET defaults to 10 and blocks locally once that semaphore is full, which would cap
    /// multiplexing below a server configured for more sessions. Raising it to a safe upper bound
    /// lets <see cref="SharedSshClient"/> learn the server's actual limit dynamically.
    /// </summary>
    public const int MaxSessionsPerTransport = 100;

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(SshConnectionFactory));

    /// <summary>One keyboard-interactive prompt the stored password cannot fill.</summary>
    public readonly record struct KeyboardInteractiveChallenge(
        string Host,
        int Port,
        string Username,
        string Request,
        bool IsEchoed,
        string Instruction);

    // Default key file names tried under ~/.ssh, in preference order, when a
    // connection has neither a password nor an explicit key path — mirrors the
    // OpenSSH client's default lookup convention.
    private static readonly string[] DefaultKeyNames = { "id_ed25519", "id_ecdsa", "id_rsa" };

    /// <summary>
    /// Produces a <see cref="ConnectionInfo"/>. Tries, in order: an explicit private
    /// key, then a stored password (+ keyboard-interactive); failing a password, it
    /// falls back to ssh-agent / Pageant identities and the default <c>~/.ssh</c> keys.
    /// </summary>
    /// <exception cref="InvalidOperationException">When no username is set, or no usable credential is available.</exception>
    /// <param name="dialHost">Where to actually connect when it differs from the connection's
    /// host — the loopback end of a jump tunnel. Prompts still name the real host.</param>
    /// <param name="dialPort">Port to connect to together with <paramref name="dialHost"/>.</param>
    /// <param name="promptUser">Answers keyboard-interactive prompts the stored password cannot
    /// (OTP, extra PAM fields); null makes such a prompt fail the login.</param>
    public static ConnectionInfo Build(
        Connection connection,
        Func<KeyboardInteractiveChallenge, string?>? promptUser = null,
        string? dialHost = null,
        int? dialPort = null) => Build(connection, promptUser, dialHost, dialPort, null);

    internal static ConnectionInfo Build(Connection connection,
        Func<KeyboardInteractiveChallenge, string?>? promptUser, string? dialHost, int? dialPort,
        SshMfaAttempt? mfa)
    {
        if (string.IsNullOrWhiteSpace(connection.Host))
            throw new InvalidOperationException("Host is empty.");
        if (string.IsNullOrWhiteSpace(connection.Username))
            throw new InvalidOperationException("Username is required for SSH.");

        var host = connection.Host.Trim();
        var port = connection.Port > 0 ? connection.Port : 22;
        var user = connection.Username.Trim();
        var password = PasswordProtector.Decrypt(connection.EncryptedPassword);
        var passphrase = PasswordProtector.Decrypt(connection.EncryptedPrivateKeyPassphrase);

        var methods = new List<AuthenticationMethod>();
        var hasExplicitKey = !string.IsNullOrWhiteSpace(connection.PrivateKeyPath);
        var explicitKeyProblem = DescribeUnusableExplicitKey(connection);

        // 1. Explicit private key (with optional passphrase).
        if (hasExplicitKey && explicitKeyProblem is null)
        {
            var keyFile = TryLoadKey(connection.PrivateKeyPath, passphrase);
            if (keyFile is null)
            {
                // Present but unreadable: wrong passphrase, or a format SSH.NET cannot
                // parse. Same class of configuration mistake as a missing file.
                explicitKeyProblem =
                    $"Private key file could not be loaded: {connection.PrivateKeyPath}";
            }
            else
            {
                methods.Add(new PrivateKeyAuthenticationMethod(user, keyFile));
            }
        }

        // Report it even when another method will carry the connection. Falling back to
        // a password or an agent key without a word means a broken key path stays hidden
        // until the day it is the only credential left, and then it fails at connect time
        // with no history of having ever been wrong.
        if (explicitKeyProblem is not null)
            Log.ZLogWarning($"{explicitKeyProblem} (connection '{connection.Name}')");

        if (!string.IsNullOrEmpty(password))
        {
            // 2. Stored password. Many sshd setups expose password auth only via
            //    PAM/keyboard-interactive, so that method is attached below.
            methods.Add(new PasswordAuthenticationMethod(user, password));
        }
        else
        {
            // 3. No password: fall back to key-based auth following the OpenSSH client
            //    convention — ssh-agent / Pageant identities, then the default
            //    ~/.ssh keys. Gated on "no
            //    password" so a connection that does use a password isn't sprayed
            //    with extra key attempts (which can trip the server's MaxAuthTries).
            var agentKeys = TryGetAgentKeys();
            if (agentKeys.Count > 0)
                methods.Add(new PrivateKeyAuthenticationMethod(user, agentKeys.ToArray()));

            if (!hasExplicitKey)
            {
                foreach (var keyFile in LoadDefaultKeys(passphrase))
                    methods.Add(new PrivateKeyAuthenticationMethod(user, keyFile));
            }
        }

        if (methods.Count == 0)
        {
            throw new InvalidOperationException(
                explicitKeyProblem
                ?? "No usable credential: set a password or private key, "
                   + "or load a key into ssh-agent / Pageant.");
        }

        // Keyboard-interactive last so a working key or password is tried first.
        // A later KI round can ask for an OTP, or it can accompany the password
        // in the same round. Decrypt the TOTP seed only when it is needed.
        var keyboard = new KeyboardInteractiveAuthenticationMethod(user);
        var conversation = new KeyboardInteractiveConversation();
        var context = new KeyboardInteractiveChallenge(host, port, user, "", false, "");
        mfa ??= SshMfaAttempt.Load(connection);
        Func<string?>? generateTotp = mfa is null ? null : mfa.GenerateCode;
        Func<string, bool>? matchTotp = mfa is { Input.Mode: SshMfaInputMode.MatchPrompt } ? mfa.Input.MatchesPrompt : null;
        keyboard.AuthenticationPrompt += (_, e) =>
        {
            HandleAuthenticationPrompt(e, password, conversation, context, promptUser, generateTotp, matchTotp);
            if (mfa is not null && (conversation.TotpSupplied || conversation.TotpAnsweredManually))
                mfa.CodeSubmitted = true;
        };
        methods.Add(keyboard);

        return new ConnectionInfo(dialHost ?? host, dialPort ?? port, user, methods.ToArray())
        {
            MaxSessions = MaxSessionsPerTransport,
        };
    }

    /// <summary>
    /// Describes a configured private key that cannot be used, or null when the
    /// connection has no explicit key path or the file is there. Path-only, so it is
    /// deterministic and safe to call without the master password unlocked.
    /// </summary>
    public static string? DescribeUnusableExplicitKey(Connection connection)
    {
        var path = connection.PrivateKeyPath;
        if (string.IsNullOrWhiteSpace(path))
            return null;

        return File.Exists(path) ? null : $"Private key file not found: {path}";
    }

    /// <summary>Per-authentication state: keyboard-interactive is a multi-round
    /// conversation, and what is safe to answer depends on what came before.</summary>
    internal sealed class KeyboardInteractiveConversation
    {
        public bool PasswordSupplied { get; set; }
        public bool TotpSupplied { get; set; }
        public bool TotpAnsweredManually { get; set; }
    }

    /// <summary>
    /// Connect-time keyboard-interactive handler: fill password prompts from the
    /// stored secret, generate a configured TOTP when the challenge matches, and
    /// ask the user for the remaining responses.
    /// Throws instead of returning with a null <see cref="AuthenticationPrompt.Response"/>,
    /// which SSH.NET otherwise surfaces as an unreadable ArgumentNullException.
    /// </summary>
    internal static void HandleAuthenticationPrompt(
        AuthenticationPromptEventArgs e,
        string password,
        KeyboardInteractiveConversation conversation,
        KeyboardInteractiveChallenge context,
        Func<KeyboardInteractiveChallenge, string?>? askUser,
        Func<string?>? generateTotp = null,
        Func<string, bool>? matchTotp = null)
    {
        if (!string.IsNullOrEmpty(password))
            AnswerPasswordPrompts(e, password, conversation, allowUnlabelled: generateTotp is null, matchTotp);

        context = context with { Instruction = e.Instruction ?? "" };
        var otherFactorInstruction = OtherFactorWording.IsMatch(context.Instruction);
        void AskForPrompt(AuthenticationPrompt prompt)
        {
            AskForResponse(prompt, context, askUser);
            var request = prompt.Request ?? "";
            if (generateTotp is not null && !string.IsNullOrWhiteSpace(prompt.Response) && !otherFactorInstruction
                && !OtherFactorWording.IsMatch(request)
                && (LooksLikeTotpPrompt(request) || matchTotp?.Invoke(request) == true))
            {
                conversation.TotpAnsweredManually = true;
            }
        }

        AuthenticationPrompt? totpPrompt = null;
        if (generateTotp is not null && !conversation.TotpSupplied
            && !conversation.TotpAnsweredManually && !otherFactorInstruction)
        {
            var candidates = e.Prompts.Where(prompt =>
            {
                var request = prompt.Request ?? "";
                return prompt.Response is null && !prompt.IsEchoed
                    && (matchTotp ?? LooksLikeTotpPrompt)(request)
                    && !OtherFactorWording.IsMatch(request);
            }).Take(2).ToArray();
            if (candidates.Length == 1)
                totpPrompt = candidates[0];
        }
        foreach (var prompt in e.Prompts)
        {
            if (prompt.Response is null && !ReferenceEquals(prompt, totpPrompt))
                AskForPrompt(prompt);
        }

        // Generate just before replying, since another prompt in the round may have
        // blocked on the GUI. A server that asks again gets the manual prompt.
        if (totpPrompt is null)
            return;
        if (generateTotp!() is { } code)
        {
            totpPrompt.Response = code;
            conversation.TotpSupplied = true;
        }
        else
        {
            AskForPrompt(totpPrompt);
        }
    }

    private static void AskForResponse(AuthenticationPrompt prompt, KeyboardInteractiveChallenge context,
        Func<KeyboardInteractiveChallenge, string?>? askUser)
    {
        var request = prompt.Request ?? "";
        if (askUser is null)
            throw new InvalidOperationException(
                $"The server asked for \"{request.Trim()}\" during SSH authentication.");

        prompt.Response = askUser(context with { Request = request, IsEchoed = prompt.IsEchoed })
            ?? throw new InvalidOperationException($"SSH authentication cancelled ({request.Trim()}).");
    }

    /// <summary>
    /// Fills in keyboard-interactive prompts. Matching the English word "password" is
    /// only a heuristic: a server running under a non-English locale asks for "密码" or
    /// "Passwort", and the request text is whatever PAM was configured to print. So the
    /// keyword is a strong hint, and an unlabelled single hidden prompt is answered too.
    ///
    /// Two things are never answered with the password:
    ///
    /// Echoed prompts, which ask for a user name or an OTP — sending the password there
    /// puts it in the server's logs.
    ///
    /// Anything that reads as a second factor. MFA's second round is usually one hidden
    /// "Verification code:" prompt and nothing else, which is shaped exactly like the
    /// unlabelled password challenge the fallback exists for. Submitting the password as
    /// the code fails the login and burns an attempt against the lockout counter, so
    /// second-factor wording is refused outright, and the fallback additionally gives up
    /// once the password has already been supplied in this conversation.
    /// </summary>
    internal static void AnswerPasswordPrompts(
        AuthenticationPromptEventArgs e,
        string password,
        KeyboardInteractiveConversation conversation,
        bool allowUnlabelled = true,
        Func<string, bool>? matchTotp = null)
    {
        bool IsSecondFactor(string? request)
        {
            var text = request ?? "";
            return LooksLikeSecondFactorPrompt(text) || matchTotp?.Invoke(text) == true;
        }

        var prompts = e.Prompts.ToArray();
        var answered = false;
        foreach (var prompt in prompts)
        {
            var request = prompt.Request ?? "";
            if (prompt.IsEchoed
                || IsSecondFactor(request)
                || !LooksLikePasswordPrompt(request))
            {
                continue;
            }

            prompt.Response = password;
            answered = true;
        }

        if (answered)
        {
            conversation.PasswordSupplied = true;
            return;
        }

        // The password has already gone out, so a further unlabelled hidden prompt is
        // the next factor, not a retry of the first one.
        if (!allowUnlabelled || conversation.PasswordSupplied)
            return;

        var hidden = prompts
            .Where(prompt => !prompt.IsEchoed && !IsSecondFactor(prompt.Request))
            .ToArray();
        if (hidden.Length != 1 || prompts.Any(prompt => IsSecondFactor(prompt.Request)))
            return;

        hidden[0].Response = password;
        conversation.PasswordSupplied = true;
    }

    private static readonly string[] PasswordPromptKeywords =
    [
        "password",   // English, and the default PAM prompt regardless of locale
        "passwort",   // German
        "mot de passe", // French
        "contraseña", // Spanish
        "senha",      // Portuguese
        "пароль",     // Russian
        "密码",        // Simplified Chinese
        "密碼",        // Traditional Chinese
        "パスワード",    // Japanese
        "비밀번호",      // Korean
    ];

    private static bool LooksLikePasswordPrompt(string request) =>
        PasswordPromptKeywords.Any(keyword =>
            request.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Wording used by the second factor of an MFA login. Deliberately specific phrases:
    /// a bare "code" would match non-TOTP prompts, while "passcode" is excluded from
    /// automatic TOTP/password submission (routed to manual input via
    /// <see cref="AdditionalSecondFactorKeywords"/>).
    /// </summary>
    private static readonly string[] TotpPromptKeywords =
    [
        "verification code",
        "verify code",
        "security code",
        "2nd password",
        "second password",
        "验证码",
        "驗證碼",
        "动态口令",
        "動態口令",
        "动态码",
        "動態碼",
        "动态密码",
        "動態密碼",
        "二次密码",
        "二次密碼",
        "二次验证",
        "二次驗證",
        "两步验证",
        "兩步驗證",
        "双因素",
        "雙因素",
        "確認コード",           // Japanese
        "ワンタイム",
        "인증 코드",            // Korean
        "일회용",
        "bestätigungscode",   // German
        "einmalcode",
        "code de vérification", // French
        "code à usage unique",
        "código de verificación", // Spanish
        "код подтверждения",  // Russian
        "одноразов",
    ];

    private static readonly Regex TotpWording = new(
        @"\b(?:(?:totp|otp|2fa|mfa)(?:[\s_-]*(?:(?:auth(?:entication)?|verification)[\s_-]+)?(?:code|password|token))?|authenticator|two[- ]?factor(?:[\s_-]+(?:code|password|auth(?:entication)?))?|one[- ]?time[\s_-]+(?:code|password|passcode))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OtherFactorWording = new(
        @"\b(?:(?:sms|duo|yubikey)\w*|e-mail|email|text message|sent to|push|recovery|backup|scratch)\b|短信|简讯|短訊|邮件|郵件|推送|恢复码|復原碼|备份码|備份碼",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Some server prompts join or punctuate these terms, for example "DuoPush".
    // Use them to guard the stored password without assuming they stand for TOTP.
    private static readonly string[] AdditionalSecondFactorKeywords =
    [
        "mfa", "2fa", "two-factor", "two factor", "second factor", "2nd password",
        "one-time", "one time", "onetime", "otp", "passcode", "authenticator",
        "duo", "yubikey", "token:", "二次验证", "二次驗證", "令牌",
    ];

    private static bool LooksLikeTotpPrompt(string request) =>
        TotpWording.IsMatch(request) || TotpPromptKeywords.Any(keyword =>
            request.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="request"/> reads like a standard TOTP prompt (and not another
    /// second factor such as SMS, email, Duo push, or recovery codes). Shared by SSH
    /// keyboard-interactive authentication and default terminal prompt detection.
    /// </summary>
    internal static bool IsDefaultTotpPrompt(string request) =>
        LooksLikeTotpPrompt(request) && !OtherFactorWording.IsMatch(request);

    private static bool LooksLikeSecondFactorPrompt(string request) =>
        LooksLikeTotpPrompt(request) || OtherFactorWording.IsMatch(request)
        || AdditionalSecondFactorKeywords.Any(keyword => request.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    private static PrivateKeyFile? TryLoadKey(string path, string? passphrase)
    {
        try
        {
            return string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(path)
                : new PrivateKeyFile(path, passphrase);
        }
        catch
        {
            // Encrypted key without the right passphrase, or an unsupported format.
            return null;
        }
    }

    private static IEnumerable<PrivateKeyFile> LoadDefaultKeys(string? passphrase)
    {
        string sshDir;
        try
        {
            sshDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        }
        catch
        {
            yield break;
        }

        foreach (var name in DefaultKeyNames)
        {
            var path = Path.Combine(sshDir, name);
            if (!File.Exists(path))
                continue;

            var keyFile = TryLoadKey(path, passphrase);
            if (keyFile is not null)
                yield return keyFile;
        }
    }

    private static List<IPrivateKeySource> TryGetAgentKeys()
    {
        var keys = new List<IPrivateKeySource>();
        AddAgentKeys(keys, () => new SshAgent().RequestIdentities());   // OpenSSH agent
        if (IsPageantRunning())
            AddAgentKeys(keys, () => new Pageant().RequestIdentities());    // PuTTY Pageant
        return keys;
    }

    private static void AddAgentKeys(List<IPrivateKeySource> keys, Func<IEnumerable<IPrivateKeySource>> fetch)
    {
        try
        {
            // Run the agent IPC on a worker and bound it: a missing or unresponsive
            // agent must not stall the connection. Materialize inside the task so the
            // actual IPC runs under the timeout, not later during AddRange.
            var task = Task.Run(() => new List<IPrivateKeySource>(fetch()));
            if (task.Wait(TimeSpan.FromSeconds(2)))
                keys.AddRange(task.Result);
            else
                _ = task.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
        }
        catch
        {
            // Agent not running, not available on this platform, or timed out — ignore
            // and let the other methods carry the connection.
        }
    }

    private static bool IsPageantRunning() =>
        OperatingSystem.IsWindows() && FindWindow("Pageant", "Pageant") != IntPtr.Zero;

    [DllImport("user32.dll", EntryPoint = "FindWindowA", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);
}
