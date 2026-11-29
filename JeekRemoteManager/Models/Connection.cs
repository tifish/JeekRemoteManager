using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace JeekRemoteManager.Models;

/// <summary>
/// A single remote connection (SSH, RDP, VNC, or a local WSL distribution). Each
/// instance is persisted to its own file on disk by <see cref="Services.ConnectionStore"/>.
/// </summary>
public class Connection
{
    /// <summary>
    /// Stable identity used to associate machine-local state such as AI conversation
    /// history. Renaming or moving a connection preserves it; copying creates a new one.
    /// Legacy files receive an id the first time they are loaded.
    /// </summary>
    public string ConnectionId { get; set; } = "";

    public ConnectionType Type { get; set; } = ConnectionType.Ssh;

    /// <summary>Display name. Also used as the file name on disk.</summary>
    public string Name { get; set; } = "New Connection";

    /// <summary>Optional short label shown in front of <see cref="Name"/> in the tree and tab titles.</summary>
    public string ShortName { get; set; } = "";

    /// <summary><see cref="Name"/> prefixed with the bracketed <see cref="ShortName"/> when one is set.</summary>
    [JsonIgnore]
    public string DisplayName => FormatDisplayName(ShortName, Name);

    public static string FormatDisplayName(string? shortName, string name) =>
        string.IsNullOrWhiteSpace(shortName) ? name : $"[{shortName.Trim()}] {name}";

    public string Host { get; set; } = "";

    /// <summary>TCP port. Defaults to 22 (SSH), 3389 (RDP) or 5900 (VNC).</summary>
    public int Port { get; set; } = 22;

    public string Username { get; set; } = "";

    /// <summary>
    /// Master-password-encrypted jrm1 blob. Never stored in plain text. Use
    /// <see cref="Services.PasswordProtector"/> to read/write the clear value.
    /// </summary>
    public string EncryptedPassword { get; set; } = "";

    // --- SSH specific ---

    /// <summary>Terminal type advertised to servers that lack an xterm-256color terminfo entry.</summary>
    public const string DefaultTerminalType = "xterm-256color";

    /// <summary>
    /// TERM value sent during the SSH PTY request. Defaults to "xterm-256color";
    /// set to "xterm" for hosts that lack a 256-color terminfo entry and warn at login.
    /// </summary>
    public string TerminalType { get; set; } = DefaultTerminalType;

    /// <summary>
    /// Character encoding the remote shell speaks: "UTF-8" (default) or a legacy code page
    /// such as "GBK". See <see cref="Services.TerminalEncoding"/>. SSH only.
    /// </summary>
    public string TerminalEncoding { get; set; } = Services.TerminalEncoding.DefaultName;

    /// <summary>Optional path to a private key file (ssh -i).</summary>
    public string PrivateKeyPath { get; set; } = "";

    /// <summary>
    /// Master-password-encrypted passphrase for the private key (jrm1 blob), or
    /// empty when the key is unencrypted. Read/write via <see cref="Services.PasswordProtector"/>.
    /// </summary>
    public string EncryptedPrivateKeyPassphrase { get; set; } = "";

    /// <summary>Optional stable reference to a shared SSH MFA profile.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? SshMfaProfileId { get; set; }

    // The active profile store is attached when the connection is loaded.
    internal Services.SshMfaProfileStore? SshMfaProfiles { get; set; }

    /// <summary>
    /// Commands typed into the shell automatically after login, one per line.
    /// Each line is sent only after the remote output has gone quiet, so bastion
    /// menus, sudo prompts, etc. are on screen before their answer is typed.
    /// A "#select &lt;name&gt;" line picks the menu entry matching that name instead of a
    /// fixed number, which shifts when assets are added to a bastion menu; "#key Enter"
    /// sends one raw key, and "#pagekey &lt;key&gt;" configures long-menu paging.
    /// Structured bastion reuse uses #reuse-enter, #duplicate, and #reuse-leave sections.
    /// "#template 1" through "#template 4" expand the fixed fragments from this
    /// connection's automatically associated bastion template. "{{name}}",
    /// "{{host}}", "{{port}}", and "{{username}}" resolve from this connection
    /// after template expansion.
    /// </summary>
    public string LoginCommands { get; set; } = "";

    private BastionLoginProfile? _resolvedBastionProfile;
    private volatile bool _bastionProfileResolved;

    // The active bastion template store is attached when the connection is loaded so
    // template resolution (which hashes decrypted credentials) runs on demand rather
    // than for every connection during tree load.
    internal Services.BastionLoginProfileStore? BastionProfiles { get; set; }

    /// <summary>The shared template resolved lazily from <see cref="BastionProfiles"/>; never serialized.</summary>
    [JsonIgnore]
    public BastionLoginProfile? ResolvedBastionProfile
    {
        get
        {
            if (!_bastionProfileResolved && BastionProfiles is { } profiles)
                profiles.Resolve(this);
            return _resolvedBastionProfile;
        }
        set
        {
            _resolvedBastionProfile = value;
            _bastionProfileResolved = true;
        }
    }

    /// <summary>
    /// The expanded workflow used by terminals, monitors, and the session pool.
    /// Invalid/missing template references resolve to no commands; connection startup
    /// calls <see cref="TryResolveLoginCommands"/> first and reports the exact error.
    /// </summary>
    [JsonIgnore]
    public string EffectiveLoginCommands =>
        TryResolveLoginCommands(out var commands, out _) ? commands : "";

    public bool TryResolveLoginCommands(out string commands, out string error)
    {
        var template = Services.LoginCommandSequence.ContainsTemplateDirective(LoginCommands)
            ? ResolvedBastionProfile
            : null;
        return Services.LoginCommandSequence.TryResolve(
            LoginCommands,
            template,
            this,
            out commands,
            out error);
    }

    [JsonIgnore]
    public bool UsesBastionProfile =>
        ResolvedBastionProfile is not null;

    /// <summary>Open the server monitor after an SSH shell logs in.</summary>
    public bool AutoOpenMonitorPanel { get; set; }

    // The AI panel is opened by the global AiAutoOpenPanel setting, not per
    // connection; a legacy "AutoOpenAiPanel" key in old files is ignored.

    /// <summary>Open the file browser after an SSH shell logs in.</summary>
    public bool AutoOpenFileBrowserPanel { get; set; }

    /// <summary>Record every session of this connection to a plain-text log file.</summary>
    public bool AutoLogSession { get; set; }

    /// <summary>
    /// Stable identity of another saved SSH connection to hop through (ProxyJump;
    /// for VNC, the SSH tunnel). Empty dials directly. Renames and moves preserve the reference.
    /// </summary>
    public string JumpHostConnectionId { get; set; } = "";

    /// <summary>
    /// Port forwards started with each dial, one per line: "L 8080 db:5432",
    /// "R 9000 localhost:3000", "D 1080". See <see cref="Services.SshPortForwarding"/>.
    /// </summary>
    public string PortForwards { get; set; } = "";

    /// <summary>Per-connection parameter bindings for reusable SSH scripts.</summary>
    public List<ConnectionScriptBinding> ScriptBindings { get; set; } = new();

    // --- WSL specific ---

    /// <summary>WSL distribution name (wsl -d). Empty means the default distribution.</summary>
    public string WslDistro { get; set; } = "";

    /// <summary>Initial directory inside the distribution (wsl --cd). Empty = the user's home.</summary>
    public string WslStartDirectory { get; set; } = "";

    // --- RDP specific ---

    /// <summary>When true, mstsc launches full screen; otherwise windowed.</summary>
    public bool RdpFullScreen { get; set; } = true;

    /// <summary>When true (and full screen), spans the session across all monitors.</summary>
    public bool RdpUseAllMonitors { get; set; } = false;

    public int RdpWidth { get; set; } = 1280;

    public int RdpHeight { get; set; } = 720;

    /// <summary>Share the local clipboard with the remote session.</summary>
    public bool RdpRedirectClipboard { get; set; } = true;

    /// <summary>Share local drives with the remote session.</summary>
    public bool RdpRedirectDrives { get; set; } = false;

    /// <summary>Play remote audio on this (local) machine.</summary>
    public bool RdpRedirectAudioPlayback { get; set; } = true;

    /// <summary>Capture the local microphone and send it to the remote session.</summary>
    public bool RdpRedirectMicrophone { get; set; } = false;

    // --- VNC specific ---

    /// <summary>Start the viewer full screen.</summary>
    public bool VncFullScreen { get; set; } = false;

    /// <summary>Send no keyboard or mouse input to the server.</summary>
    public bool VncViewOnly { get; set; } = false;

    /// <summary>Leave other viewers connected instead of asking the server to drop them.</summary>
    public bool VncShared { get; set; } = true;

    /// <summary>Free-form note shown in the editor.</summary>
    public string Notes { get; set; } = "";

    /// <summary>Default port for the given connection type.</summary>
    public static int DefaultPort(ConnectionType type) => type switch
    {
        ConnectionType.Rdp => 3389,
        ConnectionType.Vnc => 5900,
        _ => 22,
    };

    [JsonIgnore]
    public bool IsSsh => Type == ConnectionType.Ssh;

    [JsonIgnore]
    public bool IsRdp => Type == ConnectionType.Rdp;

    [JsonIgnore]
    public bool IsWsl => Type == ConnectionType.Wsl;

    [JsonIgnore]
    public bool IsVnc => Type == ConnectionType.Vnc;

    /// <summary>What this connection points at, for status/log messages:
    /// the host for SSH/RDP/VNC, the distribution (or "WSL") for WSL.</summary>
    [JsonIgnore]
    public string TargetLabel => IsWsl
        ? (string.IsNullOrWhiteSpace(WslDistro) ? "WSL" : WslDistro.Trim())
        : Host;
}
