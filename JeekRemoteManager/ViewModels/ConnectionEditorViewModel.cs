using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.ViewModels;

/// <summary>
/// Shared jump-host drop contract implemented by both the single-connection and
/// multi-connection editors so tree drag-and-drop handles them uniformly.
/// </summary>
public interface IJumpHostDropTarget
{
    string ValidateJumpHostDrop(string path);
    bool TrySetJumpHostFromTree(string path);
    void ReportJumpHostDropError(string error);
    void ClearJumpHost();
}

/// <summary>
/// Editable view of a single connection. Loaded from a <see cref="Connection"/>
/// and applied back to it on save. The password is held in clear text only in
/// memory while editing.
/// </summary>
public partial class ConnectionEditorViewModel : ViewModelBase, IJumpHostDropTarget
{
    private BastionLoginProfileStore? _bastionProfiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSsh))]
    [NotifyPropertyChangedFor(nameof(IsRdp))]
    [NotifyPropertyChangedFor(nameof(IsWsl))]
    [NotifyPropertyChangedFor(nameof(IsVnc))]
    [NotifyPropertyChangedFor(nameof(HasHostPort))]
    [NotifyPropertyChangedFor(nameof(HasPassword))]
    [NotifyPropertyChangedFor(nameof(SupportsScripts))]
    [NotifyPropertyChangedFor(nameof(ShowNoWslDistrosHint))]
    [NotifyPropertyChangedFor(nameof(TypeDisplay))]
    [NotifyPropertyChangedFor(nameof(ProtocolIcon))]
    private ConnectionType _type = ConnectionType.Ssh;

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private string _shortName = "";

    [ObservableProperty]
    private string _host = "";

    [ObservableProperty]
    private int _port = 22;

    [ObservableProperty]
    private string _username = "";

    [ObservableProperty]
    private string _password = "";

    /// <summary>
    /// The password ciphertext exactly as stored on disk. Kept so that a password we
    /// could not decrypt (e.g. it belongs to a different master password) is never
    /// silently destroyed on auto-save.
    /// </summary>
    private string _originalEncryptedPassword = "";

    /// <summary>
    /// True when the stored password is non-empty but could not be decrypted with the
    /// current master password. While true the cleartext box is empty; the original
    /// ciphertext is preserved unless the user types a new password.
    /// </summary>
    [ObservableProperty]
    private bool _passwordDecryptFailed;

    private bool _passwordEdited;

    // SSH
    [ObservableProperty]
    private string _terminalType = Connection.DefaultTerminalType;

    [ObservableProperty]
    private string _terminalEncoding = Services.TerminalEncoding.DefaultName;

    /// <summary>Encodings offered for an SSH session's terminal.</summary>
    public static string[] AvailableTerminalEncodings => Services.TerminalEncoding.Names;

    [ObservableProperty]
    private string _privateKeyPath = "";

    [ObservableProperty]
    private string _privateKeyPassphrase = "";

    /// <summary>The passphrase ciphertext as stored on disk; preserved so a passphrase
    /// we could not decrypt (different master password) is never clobbered on save.</summary>
    private string _originalEncryptedPassphrase = "";

    [ObservableProperty]
    private bool _passphraseDecryptFailed;

    private bool _passphraseEdited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSshMfaProfile))]
    private Guid? _sshMfaProfileId;

    public ObservableCollection<SshMfaProfileChoice> SshMfaProfileChoices { get; } = [];

    public SshMfaProfileChoice? SelectedSshMfaProfile
    {
        get => SshMfaProfileChoices.FirstOrDefault(profile => profile.Id == SshMfaProfileId);
        set
        {
            // The ComboBox temporarily clears selection when the list is refreshed.
            if (value is not null)
                SshMfaProfileId = value.Id;
        }
    }

    internal void SetSshMfaProfileChoices(IReadOnlyList<SshMfaProfileChoice> profiles)
    {
        List<SshMfaProfileChoice> choices = [new(null, L("SshMfaNone")), .. profiles];
        if (SshMfaProfileId is { } id && choices.All(profile => profile.Id != id))
            choices.Add(new(id, L("SshMfaMissing")));

        // Retain items by ID so a label change doesn't drop the ComboBox selection.
        for (var index = 0; index < choices.Count; index++)
        {
            var choice = choices[index];
            var existing = SshMfaProfileChoices.Skip(index).FirstOrDefault(item => item.Id == choice.Id);
            if (existing is null)
            {
                SshMfaProfileChoices.Insert(index, choice);
                continue;
            }

            existing.Name = choice.Name;
            var existingIndex = SshMfaProfileChoices.IndexOf(existing);
            if (existingIndex != index)
                SshMfaProfileChoices.Move(existingIndex, index);
        }

        while (SshMfaProfileChoices.Count > choices.Count)
            SshMfaProfileChoices.RemoveAt(SshMfaProfileChoices.Count - 1);
        OnPropertyChanged(nameof(SelectedSshMfaProfile));
    }

    [ObservableProperty]
    private string _loginCommands = "";

    [ObservableProperty]
    private bool _hasBastionProfile;

    [ObservableProperty]
    private string _bastionTemplateId = "";

    [ObservableProperty]
    private string _bastionProfileEndpoint = "";

    [ObservableProperty]
    private string _bastionTemplateSegment1 = "";

    [ObservableProperty]
    private string _bastionTemplateSegment2 = "";

    [ObservableProperty]
    private string _bastionTemplateSegment3 = "";

    [ObservableProperty]
    private string _bastionTemplateSegment4 = "";

    private BastionLoginProfile? CurrentBastionTemplate =>
        !HasBastionProfile
            ? null
            : new BastionLoginProfile
            {
                Id = BastionTemplateId,
                EndpointLabel = BastionProfileEndpoint,
                Segments =
                [
                    BastionTemplateSegment1,
                    BastionTemplateSegment2,
                    BastionTemplateSegment3,
                    BastionTemplateSegment4,
                ],
            };

    private string? _cachedLoginCommandsValidationMessage;

    public string LoginCommandsValidationMessage =>
        _cachedLoginCommandsValidationMessage ??= string.Join(
            System.Environment.NewLine,
            LoginCommandSequence.Validate(
                LoginCommands,
                CurrentBastionTemplate,
                CreateLoginCommandVariableConnection()));

    public bool HasLoginCommandsValidationMessage =>
        LoginCommandsValidationMessage.Length > 0;

    [ObservableProperty]
    private bool _autoOpenMonitorPanel;

    [ObservableProperty]
    private bool _autoOpenFileBrowserPanel;

    [ObservableProperty]
    private bool _autoLogSession;

    /// <summary>Stable identity selected by dragging a saved SSH connection.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JumpHostValidationMessage))]
    [NotifyPropertyChangedFor(nameof(HasJumpHostValidationMessage))]
    [NotifyPropertyChangedFor(nameof(JumpHostDisplay))]
    [NotifyPropertyChangedFor(nameof(HasJumpHost))]
    private string _jumpHostConnectionId = "";

    private string _connectionId = "";
    private System.Collections.Generic.Dictionary<string, Connection>? _jumpConnections;

    private string _jumpHostDropError = "";
    private string? _cachedJumpHostValidationMessage;

    internal bool SuppressWslDistroAutoSave { get; private set; }

    public bool HasJumpHost => !string.IsNullOrWhiteSpace(JumpHostConnectionId);

    private System.Collections.Generic.KeyValuePair<string, Connection>? CurrentJump =>
        _jumpConnections?.FirstOrDefault(pair => string.Equals(pair.Value.ConnectionId, JumpHostConnectionId,
            System.StringComparison.OrdinalIgnoreCase)) is { Value: not null } match
            ? match : null;

    public string JumpHostDisplay => CurrentJump is { } saved
        ? $"{saved.Key}  ({saved.Value.Username}@{saved.Value.Host}:{(saved.Value.Port > 0 ? saved.Value.Port : 22)})" : JumpHostConnectionId;

    partial void OnJumpHostConnectionIdChanged(string value)
    {
        _cachedJumpHostValidationMessage = null;
        ReportJumpHostDropError("");
    }

    private Connection? ResolveJumpReference(string id)
    {
        if (_jumpConnections is null)
            return null;
        var matches = _jumpConnections.Values.Where(connection => string.Equals(
            connection.ConnectionId, id, System.StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new System.InvalidOperationException($"Jump host identity '{id}' is ambiguous.");
        return matches.SingleOrDefault();
    }

    /// <summary>Uses the loaded tree snapshot; selecting never reads files or decrypts credentials.</summary>
    public void SetJumpHostConnections(System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, Connection>> connections)
    {
        _jumpConnections = connections.ToDictionary(pair => NormalizeJumpPath(pair.Key), pair => pair.Value,
            System.StringComparer.OrdinalIgnoreCase);
        _cachedJumpHostValidationMessage = null;
        OnPropertyChanged(nameof(JumpHostDisplay));
        OnPropertyChanged(nameof(JumpHostValidationMessage));
        OnPropertyChanged(nameof(HasJumpHostValidationMessage));
    }

    /// <summary>Validates a proposed tree drop without changing the current route.</summary>
    public string ValidateJumpHostDrop(string path)
    {
        if (_jumpConnections is null)
            return L("JumpHostDropSshOnly");
        try
        {
            var jump = _jumpConnections.GetValueOrDefault(NormalizeJumpPath(path));
            if (jump is not { IsSsh: true } || jump.ConnectionId.Length == 0)
                return L("JumpHostDropSshOnly");
            SshDialer.ResolveJumpRoute(new Connection { ConnectionId = _connectionId, JumpHostConnectionId = jump.ConnectionId },
                ResolveJumpReference);
            return "";
        }
        catch (System.InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Assigns only a validated saved SSH connection; invalid drops preserve the old value.</summary>
    public bool TrySetJumpHostFromTree(string path)
    {
        var error = ValidateJumpHostDrop(path);
        ReportJumpHostDropError(error);
        if (error.Length > 0)
            return false;
        JumpHostConnectionId = _jumpConnections![NormalizeJumpPath(path)].ConnectionId;
        return true;
    }

    public void ClearJumpHost()
    {
        JumpHostConnectionId = "";
        ReportJumpHostDropError("");
    }

    public void ReportJumpHostDropError(string error)
    {
        _jumpHostDropError = error;
        _cachedJumpHostValidationMessage = null;
        OnPropertyChanged(nameof(JumpHostValidationMessage));
        OnPropertyChanged(nameof(HasJumpHostValidationMessage));
    }

    public string JumpHostValidationMessage =>
        _cachedJumpHostValidationMessage ??= ComputeJumpHostValidationMessage();

    private string ComputeJumpHostValidationMessage()
    {
        if (_jumpHostDropError.Length > 0)
            return _jumpHostDropError;
        if (_jumpConnections is null || !HasJumpHost)
            return "";
        try
        {
            SshDialer.ResolveJumpRoute(new Connection
            {
                ConnectionId = _connectionId, JumpHostConnectionId = JumpHostConnectionId,
            }, ResolveJumpReference);
            return "";
        }
        catch (System.InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public bool HasJumpHostValidationMessage => JumpHostValidationMessage.Length > 0;

    private static string NormalizeJumpPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/').Trim('/');
        return normalized.EndsWith(ConnectionStore.FileExtension, System.StringComparison.OrdinalIgnoreCase)
            ? normalized[..^ConnectionStore.FileExtension.Length] : normalized;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PortForwardsValidationMessage))]
    [NotifyPropertyChangedFor(nameof(HasPortForwardsValidationMessage))]
    private string _portForwards = "";

    /// <summary>Why the port-forwarding lines do not parse, or empty.</summary>
    public string PortForwardsValidationMessage => SshPortForwarding.Validate(PortForwards) ?? "";

    public bool HasPortForwardsValidationMessage => PortForwardsValidationMessage.Length > 0;

    public ObservableCollection<ConnectionScriptBindingViewModel> ScriptBindings { get; } = new();

    // WSL
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvailableWslDistros))]
    [NotifyPropertyChangedFor(nameof(ShowNoWslDistrosHint))]
    private string _wslDistro = "";

    private string[]? _availableWslDistros;

    [ObservableProperty]
    private string _wslStartDirectory = "";

    // RDP
    [ObservableProperty]
    private bool _rdpFullScreen = true;

    [ObservableProperty]
    private bool _rdpUseAllMonitors;

    [ObservableProperty]
    private int _rdpWidth = 1280;

    [ObservableProperty]
    private int _rdpHeight = 720;

    [ObservableProperty]
    private bool _rdpRedirectClipboard = true;

    [ObservableProperty]
    private bool _rdpRedirectDrives;

    [ObservableProperty]
    private bool _rdpRedirectAudioPlayback = true;

    [ObservableProperty]
    private bool _rdpRedirectMicrophone;

    // VNC
    [ObservableProperty]
    private bool _vncFullScreen;

    [ObservableProperty]
    private bool _vncViewOnly;

    [ObservableProperty]
    private bool _vncShared = true;

    [ObservableProperty]
    private string _notes = "";

    public string ProtocolIcon => Type.ToString();

    public bool IsSsh => Type == ConnectionType.Ssh;

    public bool IsRdp => Type == ConnectionType.Rdp;

    public bool IsWsl => Type == ConnectionType.Wsl;

    public bool IsVnc => Type == ConnectionType.Vnc;

    /// <summary>WSL connections have no host/port — the editor swaps that row for
    /// the distribution selector.</summary>
    public bool HasHostPort => !IsWsl;

    /// <summary>WSL needs no password (wsl.exe runs as the local user).</summary>
    public bool HasPassword => !IsWsl;

    /// <summary>SSH scripts run through the interactive terminal, which WSL shares.</summary>
    public bool SupportsScripts => Type is ConnectionType.Ssh or ConnectionType.Wsl;

    /// <summary>Installed WSL distributions for the selector, prepending the current
    /// value when it is not (or no longer) installed.</summary>
    public string[] AvailableWslDistros
    {
        get
        {
            var current = WslDistro ?? "";
            var names = Services.WslDistroService.ListDistros().Select(d => d.Name).ToArray();
            var choices = current.Length == 0 || names.Contains(current)
                ? names
                : names.Prepend(current).ToArray();
            // Replacing an equal ItemsSource clears the ComboBox selection, which
            // writes null back to WslDistro and re-evaluates this getter recursively.
            // Keep its identity until the actual distro choices change.
            if (_availableWslDistros is null || !_availableWslDistros.SequenceEqual(choices))
                _availableWslDistros = choices;
            return _availableWslDistros;
        }
    }

    public bool ShowNoWslDistrosHint => IsWsl && AvailableWslDistros.Length == 0;

    partial void OnWslDistroChanged(string? oldValue, string newValue)
    {
        // The distro ComboBox writes null through its two-way binding while its
        // items detach/reattach (editor rebinds, the type switches). Keep the
        // previous value so the selection survives, and push it back to the
        // ComboBox once the binding storm settles without marking the editor dirty.
        if (newValue is not null)
            return;
        _wslDistro = oldValue ?? "";
        SuppressWslDistroAutoSave = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            SuppressWslDistroAutoSave = true;
            try
            {
                OnPropertyChanged(nameof(WslDistro));
            }
            finally
            {
                SuppressWslDistroAutoSave = false;
            }
        });
    }

    partial void OnTypeChanged(ConnectionType oldValue, ConnectionType newValue)
    {
        // Follow the protocol's default port unless the user chose another one.
        if (Port == Connection.DefaultPort(oldValue))
            Port = Connection.DefaultPort(newValue);
    }

    partial void OnTypeChanged(ConnectionType value)
    {
        if (value != ConnectionType.Ssh)
        {
            HasBastionProfile = false;
        }
        else if (_bastionProfiles is not null && !HasBastionProfile)
        {
            var probe = CreateLoginCommandVariableConnection();
            _bastionProfiles.Resolve(probe);
            if (probe.ResolvedBastionProfile is { } profile)
            {
                LoadProfileIntoEditor(profile);
                HasBastionProfile = true;
            }
        }

        NotifyLoginCommandPresentationChanged();

        // Switching an existing connection to WSL: preselect the default distro so
        // the selector is not blank.
        if (value == ConnectionType.Wsl && string.IsNullOrEmpty(WslDistro))
            WslDistro = Services.WslDistroService.ListDistros().FirstOrDefault(d => d.IsDefault)?.Name ?? "";
    }

    /// <summary>Connection types offered in the editor's Type selector.</summary>
    public static string[] AvailableTypeDisplays { get; } = System.Enum.GetValues<ConnectionType>()
        .Select(type => type.ToDisplayName())
        .ToArray();

    /// <summary>Common TERM values offered in the editor's terminal-type selector.</summary>
    private static readonly string[] CommonTerminalTypes =
    {
        "xterm-256color", "xterm", "screen-256color", "screen", "tmux-256color", "vt100", "linux", "ansi",
    };

    /// <summary>Terminal types for the selector, prepending the current value if it is not a known one.</summary>
    public string[] AvailableTerminalTypes =>
        CommonTerminalTypes.Contains(TerminalType)
            ? CommonTerminalTypes
            : CommonTerminalTypes.Prepend(TerminalType).ToArray();

    public string TypeDisplay
    {
        get => Type.ToDisplayName();
        set => Type = ConnectionTypeDisplay.FromDisplayName(value);
    }

    public static ConnectionEditorViewModel FromConnection(
        Connection c,
        BastionLoginProfileStore? bastionProfiles = null)
    {
        bastionProfiles?.Resolve(c);
        var profile = c.ResolvedBastionProfile;
        var vm = new ConnectionEditorViewModel
        {
            _connectionId = c.ConnectionId,
            _bastionProfiles = bastionProfiles,
            SshMfaProfileId = c.SshMfaProfileId,
            Type = c.Type,
            Name = c.Name,
            ShortName = c.ShortName,
            Host = c.Host,
            Port = c.Port,
            Username = c.Username,
            TerminalType = string.IsNullOrWhiteSpace(c.TerminalType) ? Connection.DefaultTerminalType : c.TerminalType,
            TerminalEncoding = Services.TerminalEncoding.Normalize(c.TerminalEncoding),
            PrivateKeyPath = c.PrivateKeyPath,
            LoginCommands = c.LoginCommands,
            HasBastionProfile = profile is not null,
            BastionTemplateId = profile?.Id ?? "",
            BastionProfileEndpoint = profile?.EndpointLabel ?? "",
            BastionTemplateSegment1 = profile?.GetSegment(1) ?? "",
            BastionTemplateSegment2 = profile?.GetSegment(2) ?? "",
            BastionTemplateSegment3 = profile?.GetSegment(3) ?? "",
            BastionTemplateSegment4 = profile?.GetSegment(4) ?? "",
            AutoOpenMonitorPanel = c.AutoOpenMonitorPanel,
            AutoOpenFileBrowserPanel = c.AutoOpenFileBrowserPanel,
            AutoLogSession = c.AutoLogSession,
            JumpHostConnectionId = c.JumpHostConnectionId,
            PortForwards = c.PortForwards,
            WslDistro = c.WslDistro,
            WslStartDirectory = c.WslStartDirectory,
            RdpFullScreen = c.RdpFullScreen,
            RdpUseAllMonitors = c.RdpUseAllMonitors,
            RdpWidth = c.RdpWidth,
            RdpHeight = c.RdpHeight,
            RdpRedirectClipboard = c.RdpRedirectClipboard,
            RdpRedirectDrives = c.RdpRedirectDrives,
            RdpRedirectAudioPlayback = c.RdpRedirectAudioPlayback,
            RdpRedirectMicrophone = c.RdpRedirectMicrophone,
            VncFullScreen = c.VncFullScreen,
            VncViewOnly = c.VncViewOnly,
            VncShared = c.VncShared,
            Notes = c.Notes,
        };

        foreach (var binding in c.ScriptBindings)
            vm.ScriptBindings.Add(ConnectionScriptBindingViewModel.FromModel(binding));

        // Decrypt the password, but remember the original ciphertext so we never
        // overwrite a password we could not read (see ApplyTo).
        vm._originalEncryptedPassword = c.EncryptedPassword;
        var decrypted = PasswordProtector.TryDecrypt(c.EncryptedPassword, out var clear);
        vm.PasswordDecryptFailed = !decrypted;
        vm.Password = decrypted ? clear : "";
        vm._passwordEdited = false;

        vm._originalEncryptedPassphrase = c.EncryptedPrivateKeyPassphrase;
        var passphraseDecrypted = PasswordProtector.TryDecrypt(c.EncryptedPrivateKeyPassphrase, out var clearPassphrase);
        vm.PassphraseDecryptFailed = !passphraseDecrypted;
        vm.PrivateKeyPassphrase = passphraseDecrypted ? clearPassphrase : "";
        vm._passphraseEdited = false;
        return vm;
    }

    partial void OnPasswordChanged(string value)
    {
        _passwordEdited = true;
    }

    partial void OnPrivateKeyPassphraseChanged(string value)
    {
        _passphraseEdited = true;
    }

    partial void OnNameChanged(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnHostChanged(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnPortChanged(int value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnUsernameChanged(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnLoginCommandsChanged(string value)
    {
        NotifyLoginCommandPresentationChanged();
    }

    partial void OnHasBastionProfileChanged(bool value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnBastionTemplateSegment1Changed(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnBastionTemplateSegment2Changed(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnBastionTemplateSegment3Changed(string value) =>
        NotifyLoginCommandPresentationChanged();

    partial void OnBastionTemplateSegment4Changed(string value) =>
        NotifyLoginCommandPresentationChanged();

    private void NotifyLoginCommandPresentationChanged()
    {
        _cachedLoginCommandsValidationMessage = null;
        OnPropertyChanged(nameof(LoginCommandsValidationMessage));
        OnPropertyChanged(nameof(HasLoginCommandsValidationMessage));
    }

    public IReadOnlyList<string> ValidateBastionTemplateFragment(string fragment) =>
        LoginCommandSequence.ValidateVariables(
            fragment,
            CreateLoginCommandVariableConnection());

    private Connection CreateLoginCommandVariableConnection()
    {
        var preserveExistingPassword = !_passwordEdited || (PasswordDecryptFailed && Password.Length == 0);
        var preserveExistingPassphrase = !_passphraseEdited || (PassphraseDecryptFailed && PrivateKeyPassphrase.Length == 0);
        return new()
        {
            Type = Type,
            Name = Name,
            Host = Host,
            Port = Port,
            Username = Username,
            PrivateKeyPath = PrivateKeyPath.Trim(),
            EncryptedPassword = preserveExistingPassword ? _originalEncryptedPassword : Password,
            EncryptedPrivateKeyPassphrase = preserveExistingPassphrase ? _originalEncryptedPassphrase : PrivateKeyPassphrase,
        };
    }

    /// <summary>Writes the edited values back into the given connection.</summary>
    public void ApplyTo(Connection c)
    {
        c.Type = Type;
        c.Name = string.IsNullOrWhiteSpace(Name) ? L("UnnamedConnection") : Name.Trim();
        c.ShortName = ShortName.Trim();
        c.Host = Host.Trim();
        c.Port = Port > 0 ? Port : Connection.DefaultPort(Type);
        c.Username = Username.Trim();
        c.TerminalType = string.IsNullOrWhiteSpace(TerminalType) ? Connection.DefaultTerminalType : TerminalType.Trim();
        c.TerminalEncoding = Services.TerminalEncoding.Normalize(TerminalEncoding);
        // If we could not decrypt the stored password and the user has not typed a
        // replacement, keep the original ciphertext intact instead of clobbering it
        // with an encryption of the (empty) box.
        var preserveExistingPassword = !_passwordEdited || (PasswordDecryptFailed && Password.Length == 0);
        c.EncryptedPassword = preserveExistingPassword
            ? _originalEncryptedPassword
            : PasswordProtector.Encrypt(Password);
        c.PrivateKeyPath = PrivateKeyPath.Trim();
        c.SshMfaProfileId = SshMfaProfileId;
        // Same preserve-on-undecryptable rule as the password above.
        var preserveExistingPassphrase = !_passphraseEdited || (PassphraseDecryptFailed && PrivateKeyPassphrase.Length == 0);
        c.EncryptedPrivateKeyPassphrase = preserveExistingPassphrase
            ? _originalEncryptedPassphrase
            : PasswordProtector.Encrypt(PrivateKeyPassphrase);
        ApplyBastionCommands(c);
        c.AutoOpenMonitorPanel = AutoOpenMonitorPanel;
        c.AutoOpenFileBrowserPanel = AutoOpenFileBrowserPanel;
        c.AutoLogSession = AutoLogSession;
        c.JumpHostConnectionId = JumpHostConnectionId;
        c.PortForwards = PortForwards;
        c.WslDistro = WslDistro.Trim();
        c.WslStartDirectory = WslStartDirectory.Trim();
        c.ScriptBindings = ScriptBindings
            .Select(b => b.ToModel())
            .Where(b => !string.IsNullOrWhiteSpace(b.Name))
            .GroupBy(b => b.Name, System.StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();
        c.RdpFullScreen = RdpFullScreen;
        c.RdpUseAllMonitors = RdpUseAllMonitors;
        c.RdpWidth = RdpWidth;
        c.RdpHeight = RdpHeight;
        c.RdpRedirectClipboard = RdpRedirectClipboard;
        c.RdpRedirectDrives = RdpRedirectDrives;
        c.RdpRedirectAudioPlayback = RdpRedirectAudioPlayback;
        c.RdpRedirectMicrophone = RdpRedirectMicrophone;
        c.VncFullScreen = VncFullScreen;
        c.VncViewOnly = VncViewOnly;
        c.VncShared = VncShared;
        c.Notes = Notes;
    }

    private void ApplyBastionCommands(Connection connection)
    {
        var normalizedLoginCommands =
            LoginCommandSequence.TrimSurroundingBlankLines(LoginCommands);
        connection.LoginCommands = normalizedLoginCommands;
        if (_bastionProfiles is null)
            return;

        if (!connection.IsSsh)
        {
            connection.ResolvedBastionProfile = null;
            return;
        }

        var automaticId = _bastionProfiles.AutomaticProfileId(connection);
        if (!string.Equals(BastionTemplateId, automaticId, StringComparison.Ordinal))
        {
            _bastionProfiles.Resolve(connection);
            var profile = connection.ResolvedBastionProfile!;
            LoadProfileIntoEditor(profile);
            HasBastionProfile = true;
            return;
        }

        var edited = CurrentBastionTemplate!;
        var existing = _bastionProfiles.Get(automaticId);
        if (existing is not null || edited.Segments.Any(segment => !string.IsNullOrWhiteSpace(segment)))
            _bastionProfiles.Save(edited);
        _bastionProfiles.Resolve(connection);
    }

    private void LoadProfileIntoEditor(BastionLoginProfile profile)
    {
        BastionTemplateId = profile.Id;
        BastionProfileEndpoint = profile.EndpointLabel;
        BastionTemplateSegment1 = profile.GetSegment(1);
        BastionTemplateSegment2 = profile.GetSegment(2);
        BastionTemplateSegment3 = profile.GetSegment(3);
        BastionTemplateSegment4 = profile.GetSegment(4);
    }

}
