using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using JeekTools.Agents;
using JeekTools.Agents.Acp;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.ViewModels;

/// <summary>One selectable AI panel launch mode (CLI / Windows Terminal / Desktop / IDE).</summary>
public sealed record AgentCliRunModeOption(AgentCliRunMode Mode, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Drives the AI side panel after the headless-chat rewrite: pick a local agent, host it in-app
/// (ConPTY), open it in Windows Terminal, launch a desktop app, or open the workspace folder in
/// an editor — and keep the per-tab MCP endpoint available.
/// </summary>
public sealed partial class AgentCliPanelViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly string _workingDirectory;
    private readonly Action<bool>? _onHideSshTerminalChanged;
    private readonly Func<AgentCliDescriptor, AgentCliRunMode>? _resolvePreferredRunMode;
    private readonly Func<bool>? _getAutoOpenPanel;
    private readonly Action<bool>? _setAutoOpenPanel;
    private AgentRuntime _runtime = AgentCliCatalog.Runtime;
    private readonly AgentSessionController _controller;
    private bool _disposed;
    private readonly object _captureGate = new();
    private FileStream? _captureStream;

    /// <summary>Raw VT capture file of the current embedded session (Debug MCP diagnostics), if enabled.</summary>
    public string? CaptureFilePath { get; private set; }

    /// <summary>Optional callback from the view: current terminal viewport in character cells.</summary>
    public Func<(int Cols, int Rows)>? GetViewportSize { get; set; }

    /// <summary>
    /// Optional hook run immediately before each CLI start, so the workspace can refresh
    /// <c>AGENTS.md</c>/<c>CLAUDE.md</c> and the project MCP configs (no server details on
    /// the command line).
    /// </summary>
    public Action? PrepareWorkspace { get; set; }

    /// <summary>
    /// Optional hook from the view: builds this tab's workspace identity plus the live MCP
    /// endpoint, used when linking the connection into the user's own project folders.
    /// </summary>
    public Func<AgentWorkspaceLink?>? ResolveLinkContext { get; set; }

    /// <summary>Absolute local workspace used by this agent surface.</summary>
    public string WorkingDirectory => _workingDirectory;

    /// <summary>
    /// Connection-only options are hidden by the application-wide agent, whose workspace is
    /// not attached to one SSH terminal and whose project linking lives in the main menu.
    /// </summary>
    public bool ShowConnectionOptions { get; }

    /// <summary>
    /// The host shrinks the panel to its header bar while the agent runs outside it
    /// (WT / Desktop / IDE): the body would only hold a hint. The application-wide agent
    /// owns a whole tab, so it keeps the full layout.
    /// </summary>
    private readonly bool _compactWhenExternal;

    /// <summary>Debug MCP layout probes switch modes without launching any agent.</summary>
    internal bool DebugSuppressLaunch { get; set; }

    public AgentCliPanelViewModel(
        string workingDirectory,
        string? preferredProviderLabel = null,
        bool hideSshTerminal = false,
        Action<bool>? onHideSshTerminalChanged = null,
        AgentCliRunMode preferredRunMode = AgentCliRunMode.Cli,
        Func<AgentCliDescriptor, AgentCliRunMode>? resolvePreferredRunMode = null,
        bool showConnectionOptions = true,
        Func<bool>? getAutoOpenPanel = null,
        Action<bool>? setAutoOpenPanel = null,
        bool compactWhenExternal = false)
    {
        _controller = new(_runtime);
        _controller.Stopped += OnStopped;
        _compactWhenExternal = compactWhenExternal;
        _workingDirectory = workingDirectory;
        _onHideSshTerminalChanged = onHideSshTerminalChanged;
        _resolvePreferredRunMode = resolvePreferredRunMode;
        _getAutoOpenPanel = getAutoOpenPanel;
        _setAutoOpenPanel = setAutoOpenPanel;
        _hideSshTerminal = hideSshTerminal;
        ShowConnectionOptions = showConnectionOptions;
        Directory.CreateDirectory(_workingDirectory);

        foreach (var descriptor in AgentCliCatalog.Discover(runtime: _runtime))
            Providers.Add(descriptor);

        if (Providers.Count == 0)
            Providers.Add(new(AgentCliKind.Custom, "—", new Dictionary<AgentSurface, AgentProviderInfo>()));

        _selectedProvider = AgentCliDescriptor.Preferred(Providers.Where(p => p.IsAvailable), preferredProviderLabel)
            ?? Providers.FirstOrDefault(p => p.IsAvailable)
            ?? Providers[0];

        PopulateRunModeOptions(_selectedProvider);

        // Prefer the slot for this provider, clamped to the modes it actually offers, so a
        // stored Desktop preference cannot select an agent that has no desktop protocol.
        var initialMode = _resolvePreferredRunMode?.Invoke(_selectedProvider) ?? preferredRunMode;
        _selectedRunModeOption = RunModeOptions.FirstOrDefault(o => o.Mode == initialMode)
            ?? RunModeOptions[0];

        RefreshStatusFromProvider();
        AgentCliCatalog.ConfigurationChanged += OnAgentConfigurationChanged;
    }

    private void OnAgentConfigurationChanged()
    {
        if (_disposed)
            return;

        void Reload()
        {
            if (_disposed)
                return;
            var currentId = SelectedProvider?.Id ?? "";
            var wasRunning = IsRunning;
            _runtime = AgentCliCatalog.Runtime;
            _controller.UpdateRuntime(_runtime);

            // Avoid restarting an already-running session just because the user updated settings;
            // the refreshed provider list and updated config take effect immediately for new/restarted runs.
            var previousSuppress = DebugSuppressLaunch;
            if (wasRunning)
                DebugSuppressLaunch = true;
            try
            {
                RediscoverProviders(currentId);
                RefreshStatusFromProvider();
            }
            finally
            {
                DebugSuppressLaunch = previousSuppress;
            }
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Reload();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Reload);
    }

    public ObservableCollection<AgentCliDescriptor> Providers { get; } = [];

    /// <summary>
    /// Launch modes the current provider offers. Desktop is omitted for agents without a desktop
    /// protocol, and editors offer IDE alone — so for them this list holds a single item and the
    /// picker stops being a choice.
    /// </summary>
    public ObservableCollection<AgentCliRunModeOption> RunModeOptions { get; } = [];

    [ObservableProperty]
    private AgentCliDescriptor _selectedProvider;

    [ObservableProperty]
    private AgentCliRunModeOption _selectedRunModeOption;

    /// <summary>Current launch mode (CLI / Windows Terminal / Desktop / IDE).</summary>
    public AgentCliRunMode RunMode => SelectedRunModeOption?.Mode ?? AgentCliRunMode.Cli;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusToolTip))]
    private string _statusText = "";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _hideSshTerminal;

    /// <summary>
    /// Global "open the AI panel after every SSH login" option. Read through to the shared
    /// setting rather than cached, so every open panel shows the current value.
    /// </summary>
    public bool AutoOpenPanel
    {
        get => _getAutoOpenPanel?.Invoke() ?? false;
        set
        {
            if (AutoOpenPanel == value)
                return;
            _setAutoOpenPanel?.Invoke(value);
            OnPropertyChanged();
        }
    }

    /// <summary>Re-reads options shared by all panels (another tab may have changed them).</summary>
    public void RefreshSharedOptions() => OnPropertyChanged(nameof(AutoOpenPanel));

    /// <summary>Refreshes language-dependent labels and status text without restarting the agent.</summary>
    public void RefreshLocalization()
    {
        var currentMode = RunMode;
        for (var i = 0; i < RunModeOptions.Count; i++)
        {
            var option = RunModeOptions[i];
            var updated = new AgentCliRunModeOption(option.Mode, RunModeLabel(option.Mode));
            RunModeOptions[i] = updated;
            if (option.Mode == currentMode)
            {
#pragma warning disable MVVMTK0034
                _selectedRunModeOption = updated;
#pragma warning restore MVVMTK0034
                OnPropertyChanged(nameof(SelectedRunModeOption));
            }
        }

        OnPropertyChanged(nameof(InstallActionText));
        OnPropertyChanged(nameof(InstallHelpText));
        OnPropertyChanged(nameof(ExternalHintText));
        RefreshStatusFromProvider();
        OnPropertyChanged(nameof(StatusToolTip));
        LocalizationRefreshed?.Invoke();
    }

    public event Action? LocalizationRefreshed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInstallPrompt))]
    [NotifyPropertyChangedFor(nameof(ShowInstallActionButton))]
    [NotifyPropertyChangedFor(nameof(ShowStartButton))]
    [NotifyPropertyChangedFor(nameof(ShowEmbeddedTerminal))]
    [NotifyPropertyChangedFor(nameof(ShowEmbeddedAcp))]
    [NotifyPropertyChangedFor(nameof(ShowExternalHint))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderInstallIcon))]
    [NotifyPropertyChangedFor(nameof(ShowCompactInstallButton))]
    [NotifyPropertyChangedFor(nameof(StatusToolTip))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool _isInstalling;

    /// <summary>
    /// True when the selected surface is missing and we should offer either its official install
    /// command or its download page.
    /// </summary>
    public bool ShowInstallPrompt =>
        !IsRunning
        && !IsInstalling
        && SelectedSurface?.IsAvailable != true;

    /// <summary>True when the missing surface has an executable install command or a download page.</summary>
    public bool ShowInstallActionButton =>
        ShowInstallPrompt
        && SelectedSurface?.InstallPlan?.Kind is AgentInstallKind.Command or AgentInstallKind.DownloadPage;

    /// <summary>
    /// The program behind the current provider and mode. Agents that ship several — Antigravity's
    /// CLI, desktop app, and IDE — resolve to a different one per mode, so availability, the
    /// install hint, and the launch all have to be read from here rather than the provider.
    /// </summary>
    private AgentProviderInfo? SelectedSurface => SelectedProvider.SurfaceFor(RunMode);

    /// <summary>Start is only for available, idle surfaces.</summary>
    public bool ShowStartButton =>
        !IsRunning && !IsInstalling && CanStartSelectedProvider();

    /// <summary>Label for the missing-surface action: run an installer or open its website.</summary>
    public string InstallActionText =>
        L(SelectedSurface?.CanAutoInstall == true ? "AiCliInstallNow" : "AiCliOpenDownload");

    /// <summary>Explanation below the missing-surface action.</summary>
    public string InstallHelpText =>
        L(SelectedSurface?.CanAutoInstall == true ? "AiCliInstallHint" : "AiCliDownloadHint");

    private bool IsEmbeddedMode => RunMode is AgentCliRunMode.Cli or AgentCliRunMode.Acp or AgentCliRunMode.Api;

    /// <summary>Embedded ConPTY surface (CLI mode only; hidden while the install prompt is up).</summary>
    public bool ShowEmbeddedTerminal =>
        !ShowInstallPrompt && RunMode == AgentCliRunMode.Cli;

    /// <summary>Embedded native ACP chat surface (ACP mode only; hidden while the install prompt is up).</summary>
    public bool ShowEmbeddedAcp =>
        !ShowInstallPrompt && RunMode is AgentCliRunMode.Acp or AgentCliRunMode.Api;

    /// <summary>Placeholder when the agent runs outside the side panel (WT / Desktop / IDE).</summary>
    public bool ShowExternalHint =>
        !ShowInstallPrompt && !IsEmbeddedMode;

    /// <summary>Header-bar-only layout: an external surface in a host that allows it.</summary>
    public bool IsCompact => _compactWhenExternal && !IsEmbeddedMode;

    /// <summary>Install prompt, embedded terminal or external hint below the header.</summary>
    public bool ShowPanelBody => !IsCompact;

    /// <summary>Hiding the SSH terminal only makes sense while the agent fills the panel.</summary>
    public bool ShowHideSshTerminalOption => ShowConnectionOptions && !IsCompact;

    /// <summary>Header install icon; the compact bar shows a labelled button instead.</summary>
    public bool ShowHeaderInstallIcon => ShowInstallActionButton && !IsCompact;

    /// <summary>Labelled install button in the compact bar, which has no body for the prompt.</summary>
    public bool ShowCompactInstallButton => ShowInstallActionButton && IsCompact;

    /// <summary>The compact bar has no body, so the external hint rides on the status tooltip.</summary>
    public string StatusToolTip => IsCompact && ShowExternalHint
        ? $"{StatusText}\n{ExternalHintText}"
        : StatusText;

    /// <summary>Localized hint for the external (WT / Desktop / IDE) surface.</summary>
    public string ExternalHintText => RunMode switch
    {
        AgentCliRunMode.Desktop when SelectedProvider.SurfaceFor(RunMode)?.Surface.Capabilities.SupportsWorkspace == false =>
            L("AiCliManualDesktopHint", SelectedProvider.Label, _workingDirectory),
        AgentCliRunMode.Desktop => L("AiCliDesktopHint"),
        AgentCliRunMode.Ide => L("AiCliIdeHint"),
        _ => L("AiCliExternalHint"),
    };

    /// <summary>Raised when the embedded ConPTY session should be wired to a terminal control.</summary>
    public event Action<IAgentTerminalSession>? SessionStarted;

    /// <summary>Raised when an embedded ACP session should be wired to the native chat view.</summary>
    public event Action<IAgentAcpSession>? AcpSessionStarted;

    /// <summary>
    /// Raised when the embedded session ends. <paramref name="replaced"/> is true when a new
    /// CLI is about to start (provider switch / restart) so the view should not show "session ended".
    /// <paramref name="exitDetail"/> is plain-text CLI output (e.g. config errors) when the process
    /// died with a useful message; shown in the terminal and status bar.
    /// </summary>
    public event Action<bool, string?>? SessionStopped;

    partial void OnSelectedProviderChanged(AgentCliDescriptor value)
    {
        if (value is null)
            return;

        // Rebuild options for the new provider and restore that family's stored mode
        // (e.g. OpenCode CLI/WT → Grok Desktop → T3 Code's single Desktop mode).
        if (SyncRunModeOptions(value, _resolvePreferredRunMode?.Invoke(value) ?? RunMode))
            return; // The run-mode change already requested a start.

        NotifyLayoutFlags();
        InstallCommand.NotifyCanExecuteChanged();
        RefreshStatusFromProvider();
        ApplySelection();
    }

    partial void OnSelectedRunModeOptionChanged(AgentCliRunModeOption value)
    {
        if (value is null)
            return;

        OnPropertyChanged(nameof(RunMode));
        NotifyLayoutFlags();
        InstallCommand.NotifyCanExecuteChanged();
        RefreshStatusFromProvider();
        ApplySelection();
    }

    private void ApplySelection()
    {
        if (!_disposed && !IsInstalling && !DebugSuppressLaunch)
            _ = StartAsync();
    }

    partial void OnIsRunningChanged(bool value)
    {
        NotifyLayoutFlags();
        InstallCommand.NotifyCanExecuteChanged();
    }

    partial void OnHideSshTerminalChanged(bool value) => _onHideSshTerminalChanged?.Invoke(value);

    private void NotifyLayoutFlags()
    {
        OnPropertyChanged(nameof(ShowInstallPrompt));
        OnPropertyChanged(nameof(ShowInstallActionButton));
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(ShowEmbeddedTerminal));
        OnPropertyChanged(nameof(ShowEmbeddedAcp));
        OnPropertyChanged(nameof(ShowExternalHint));
        OnPropertyChanged(nameof(ExternalHintText));
        OnPropertyChanged(nameof(IsCompact));
        OnPropertyChanged(nameof(ShowPanelBody));
        OnPropertyChanged(nameof(ShowHideSshTerminalOption));
        OnPropertyChanged(nameof(ShowHeaderInstallIcon));
        OnPropertyChanged(nameof(ShowCompactInstallButton));
        OnPropertyChanged(nameof(StatusToolTip));
        OnPropertyChanged(nameof(InstallActionText));
        OnPropertyChanged(nameof(InstallHelpText));
    }

    private static string RunModeLabel(AgentCliRunMode mode) => mode switch
    {
        AgentCliRunMode.WindowsTerminal => "Windows Terminal",
        AgentCliRunMode.Desktop => "Desktop",
        AgentCliRunMode.Ide => "IDE",
        AgentCliRunMode.Acp => "ACP",
        AgentCliRunMode.Api => "API",
        _ => "CLI",
    };

    /// <summary>Fills an empty picker for the initial provider, without touching any selection.</summary>
    private void PopulateRunModeOptions(AgentCliDescriptor kind)
    {
        RunModeOptions.Clear();
        foreach (var mode in AgentCliCatalog.RunModesFor(kind))
            RunModeOptions.Add(new AgentCliRunModeOption(mode, RunModeLabel(mode)));
    }

    /// <summary>
    /// Rebuilds the picker for <paramref name="kind"/> and lands on <paramref name="preferred"/>
    /// when that agent offers it. Wanted modes are added before stale ones are removed, so the
    /// bound selection always has an item to point at — clearing the collection would null the
    /// ComboBox's selection and drop us into a start with the wrong mode.
    /// </summary>
    /// <returns>True when the selection changed, which has already requested a start.</returns>
    private bool SyncRunModeOptions(AgentCliDescriptor kind, AgentCliRunMode preferred)
    {
        var wanted = AgentCliCatalog.RunModesFor(kind);

        foreach (var mode in wanted)
        {
            if (RunModeOptions.All(o => o.Mode != mode))
                RunModeOptions.Add(new AgentCliRunModeOption(mode, RunModeLabel(mode)));
        }

        var target = wanted.Contains(preferred) ? preferred : wanted[0];
        var changed = RunMode != target;
        if (changed)
        {
            SelectedRunModeOption = RunModeOptions.First(o => o.Mode == target);
        }
        else if (RunModeOptions.FirstOrDefault(o => o.Mode == target) is { } match
                 && !ReferenceEquals(match, SelectedRunModeOption))
        {
            // Same mode, different option instance: keep the binding on a live item. Assign the
            // backing field on purpose — going through the property would run the changed handler
            // and start the agent again, even though the mode did not actually change.
#pragma warning disable MVVMTK0034
            _selectedRunModeOption = match;
#pragma warning restore MVVMTK0034
            OnPropertyChanged(nameof(SelectedRunModeOption));
        }

        for (var i = RunModeOptions.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(RunModeOptions[i].Mode))
                RunModeOptions.RemoveAt(i);
        }

        return changed;
    }

    private bool CanStartSelectedProvider() =>
        SelectedSurface?.IsAvailable == true;

    private void RefreshStatusFromProvider()
    {
        if (IsInstalling)
            return;

        if (RunMode == AgentCliRunMode.Desktop
            && !AgentCliCatalog.SupportsDesktop(SelectedProvider))
        {
            StatusText = L("AiCliDesktopUnsupported", SelectedProvider.Label);
            return;
        }

        if (SelectedSurface?.IsAvailable == true)
        {
            StatusText = IsRunning
                ? RunMode switch
                {
                    AgentCliRunMode.WindowsTerminal => L("AiCliRunningExternal", SelectedProvider.Label),
                    AgentCliRunMode.Desktop => L("AiCliRunningDesktop", SelectedProvider.Label),
                    AgentCliRunMode.Ide => L("AiCliRunningIde", SelectedProvider.Label),
                    AgentCliRunMode.Acp => L("AiCliRunningAcp", SelectedProvider.Label),
                    AgentCliRunMode.Api => L("AiCliRunningAcp", SelectedProvider.Label),
                    _ => L("AiCliRunning", SelectedProvider.Label),
                }
                : L("AiCliReady", SelectedProvider.Label);
            return;
        }

        // Languages.tab uses {2} for newlines so the hint stays readable. Agents we cannot
        // install for the user show a download page or manual install instructions.
        StatusText = SelectedSurface?.InstallPlan?.Kind switch
        {
            AgentInstallKind.Command => string.Format(
                L("AiCliNotInstalled"),
                SelectedProvider.Label,
                SelectedSurface.InstallHint,
                Environment.NewLine),
            AgentInstallKind.DownloadPage => string.Format(
                L("AiCliNotInstalledDownload"),
                SelectedProvider.Label,
                SelectedSurface.InstallHint,
                Environment.NewLine),
            _ => string.IsNullOrWhiteSpace(SelectedSurface?.InstallHint)
                ? L("AiCliNotInstalledManual", SelectedProvider.Label)
                : string.Format(
                    L("AiCliNotInstalledInstructions"),
                    SelectedProvider.Label,
                    SelectedSurface!.InstallHint,
                    Environment.NewLine),
        };
    }

    /// <summary>
    /// Starts the selected CLI if it is available and not already running.
    /// Used when the AI panel opens so the user does not need a manual Start click.
    /// </summary>
    public Task EnsureStartedAsync()
    {
        if (_disposed || IsInstalling || DebugSuppressLaunch)
            return Task.CompletedTask;
        // Already have a live session for the current selection — do not bounce it.
        if (IsRunning || _controller.IsRunning)
            return Task.CompletedTask;
        if (!CanStartSelectedProvider())
        {
            RefreshStatusFromProvider();
            return Task.CompletedTask;
        }

        return StartAsync();
    }

    /// <summary>True when <paramref name="session"/> is still the active embedded session.</summary>
    public bool IsCurrentSession(IAgentTerminalSession session) =>
        session is not null && ReferenceEquals(_controller.Session, session);

    /// <summary>True when <paramref name="session"/> is still the active embedded ACP session.</summary>
    public bool IsCurrentAcpSession(IAgentAcpSession session) =>
        session is not null && ReferenceEquals(_controller.AcpSession, session);

    /// <summary>
    /// Active embedded ConPTY, if any. Used by the view to re-attach after TabControl
    /// unloads/reloads the AI panel without stopping the CLI process.
    /// </summary>
    public IAgentTerminalSession? EmbeddedSession => _controller.Session;

    /// <summary>Active embedded ACP session, if any.</summary>
    public IAgentAcpSession? EmbeddedAcpSession => _controller.AcpSession;

    private bool CanInstall() =>
        !IsInstalling
        && !IsRunning
        && SelectedSurface is { IsAvailable: false, InstallHint.Length: > 0 }
        && SelectedSurface.InstallPlan?.Kind is AgentInstallKind.Command or AgentInstallKind.DownloadPage;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (_disposed || !CanInstall())
            return;

        IsInstalling = true;
        StatusText = string.Format(
            L("AiCliInstalling"),
            SelectedProvider.Label,
            SelectedSurface?.InstallHint ?? "",
            Environment.NewLine);
        var kind = SelectedProvider.Id;
        // Install the surface the current mode needs — Antigravity's CLI and IDE are separate
        // downloads, so which one is missing depends on the mode the user picked.
        var surface = AgentCliCatalog.SurfaceKindFor(RunMode);
        try
        {
            if (SelectedSurface?.CanAutoInstall != true)
            {
                if (AgentCliInstaller.TryOpenDownloadPage(SelectedSurface?.InstallPlan?.DownloadPage?.AbsoluteUri, out var error))
                {
                    StatusText = L("AiCliDownloadOpened", SelectedProvider.Label);
                }
                else
                {
                    StatusText = string.Format(
                        L("AiCliDownloadFailed"),
                        SelectedProvider.Label,
                        error,
                        Environment.NewLine);
                }

                // The install happens outside this process, so pick up an agent the user
                // had already installed by hand rather than leaving it marked missing.
                RediscoverProviders(preferKind: kind);
                return;
            }

            var progress = new Progress<string>(line =>
            {
                if (_disposed || !IsInstalling)
                    return;
                // Keep the last installer line visible without flooding the status bar.
                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                    return;
                StatusText = trimmed.Length > 200 ? trimmed[..200] + "…" : trimmed;
            });

            var result = await AgentCliInstaller.InstallAsync(SelectedSurface.InstallPlan!,
                () => AgentCliCatalog.Discover(true, _runtime).FirstOrDefault(p => p.Id == kind)?
                    .Surfaces.GetValueOrDefault(surface)?.ExecutablePath, progress)
                .ConfigureAwait(true);
            RediscoverProviders(preferKind: kind);

            if (result.Success && SelectedSurface?.IsAvailable == true)
            {
                StatusText = L("AiCliInstallSucceeded", SelectedProvider.Label);
                await StartAsync().ConfigureAwait(true);
            }
            else
            {
                StatusText = string.Format(
                    L("AiCliInstallFailed"),
                    SelectedProvider.Label,
                    result.Message,
                    Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            StatusText = string.Format(
                L("AiCliInstallFailed"),
                SelectedProvider.Label,
                ex.Message,
                Environment.NewLine);
            RediscoverProviders(preferKind: kind);
        }
        finally
        {
            IsInstalling = false;
            NotifyLayoutFlags();
            InstallCommand.NotifyCanExecuteChanged();
            if (CanStartSelectedProvider() && !IsRunning)
                RefreshStatusFromProvider();
        }
    }

    /// <summary>Re-probes PATH/install folders and refreshes the provider picker.</summary>
    private void RediscoverProviders(string preferKind)
    {
        var discovered = AgentCliCatalog.Discover(true, _runtime);
        var oldCount = Providers.Count;
        foreach (var d in discovered)
            Providers.Add(d);

        var fresh = Providers.Skip(oldCount).ToList();
        if (fresh.Count == 0)
            fresh.Add(new(AgentCliKind.Custom, "—", new Dictionary<AgentSurface, AgentProviderInfo>()));
        SelectedProvider = fresh.FirstOrDefault(p => p.Id == preferKind)
            ?? fresh.FirstOrDefault(p => p.IsAvailable)
            ?? fresh[0];

        for (var i = oldCount - 1; i >= 0; i--)
            Providers.RemoveAt(i);

        NotifyLayoutFlags();
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (_disposed)
            return;

        var provider = SelectedProvider;
        var mode = RunMode;
        AgentLaunchRequest? request = null;
        try
        {
            var (cols, rows) = GetViewportSize?.Invoke() ?? (100, 30);
            var link = ShowConnectionOptions ? ResolveLinkContext?.Invoke() : null;
            request = new AgentLaunchRequest(provider.Id, AgentCliCatalog.Mode(mode),
                WorkingDirectory, AgentCliCatalog.Server(ShowConnectionOptions, link), Columns: cols, Rows: rows);
            if (CanStartSelectedProvider())
            {
                try { PrepareWorkspace?.Invoke(); }
                catch { /* Workspace refresh remains best-effort. */ }
                if (mode is AgentCliRunMode.Acp or AgentCliRunMode.Api)
                    StatusText = L("AiCliConnectingAcp", provider.Label);
            }
            var result = await _controller.StartAsync(request);
            if (_disposed || result.Status == AgentLaunchStatus.Cancelled || !ReferenceEquals(_controller.Selection, request))
                return;
            IsRunning = _controller.IsRunning || result.Status == AgentLaunchStatus.ExternalOpened;
            RefreshStatusFromProvider();
            if (result.Status == AgentLaunchStatus.Failed)
                StatusText = L("AiCliStartFailed", result.Message ?? L("AiCliDesktopLaunchFailed", provider.Label));
            else if (result.Status == AgentLaunchStatus.InstallerOpened)
                StatusText = L("AiCliDownloadOpened", provider.Label);
            if (result.Session is { } session && IsCurrentSession(session))
            {
                StartRawCaptureIfEnabled(session);
                SessionStarted?.Invoke(session);
            }
            if (result.AcpSession is { } acpSession && IsCurrentAcpSession(acpSession))
            {
                AcpSessionStarted?.Invoke(acpSession);
            }
            NotifyLayoutFlags();
        }
        catch (Exception ex)
        {
            if (!_disposed && (request == null || ReferenceEquals(_controller.Selection, request)))
                StatusText = L("AiCliStartFailed", FormatExceptionMessage(ex));
        }
    }

    [RelayCommand]
    private Task RestartAsync() => StartAsync();

    [RelayCommand]
    private Task StopAsync() => _controller.StopAsync();

    /// <summary>
    /// One-shot write of this connection's reference block and MCP entry into
    /// <paramref name="projectDirectory"/>, so agents started there can drive it. Nothing is
    /// remembered afterwards — the entry launches the local adapter and never expires.
    /// </summary>
    public bool WriteToProject(
        string projectDirectory,
        IReadOnlyCollection<string>? selectedTargetPaths = null)
    {
        if (ResolveLinkContext?.Invoke() is not { } link)
        {
            StatusText = L("AiLinkProjectUnavailable");
            return false;
        }

        try
        {
            StatusText = L(
                "AiLinkProjectDone",
                AgentProjectLink.WriteInto(link, projectDirectory, selectedTargetPaths));
            return true;
        }
        catch (Exception ex)
        {
            StatusText = L("AiLinkProjectFailed", FormatExceptionMessage(ex));
            return false;
        }
    }

    /// <summary>Takes this connection back out of a project folder the user picks.</summary>
    public bool RemoveFromProject(string projectDirectory)
    {
        if (ResolveLinkContext?.Invoke() is not { } link)
        {
            StatusText = L("AiLinkProjectUnavailable");
            return false;
        }

        try
        {
            StatusText = L("AiUnlinkProjectDone", AgentProjectLink.RemoveFrom(link, projectDirectory));
            return true;
        }
        catch (Exception ex)
        {
            StatusText = L("AiLinkProjectFailed", FormatExceptionMessage(ex));
            return false;
        }
    }

    private void OnStopped(AgentStopReason reason, int? code, string? detail)
    {
        lock (_captureGate)
        {
            try { _captureStream?.Dispose(); }
            catch (IOException) { /* Optional diagnostics must not interrupt a switch. */ }
            _captureStream = null;
        }

        var selection = _controller.Selection;
        void Update()
        {
            if (_controller.IsRunning || !ReferenceEquals(selection, _controller.Selection)) return;
            IsRunning = false;
            if (reason == AgentStopReason.Exited)
                StatusText = FormatProcessExitStatus(SelectedProvider.Label, code!.Value, detail);
            else if (reason == AgentStopReason.UserStopped && CanStartSelectedProvider())
                StatusText = L("AiCliStopped", SelectedProvider.Label);
            else if (reason == AgentStopReason.Replaced
                     && AgentCliCatalog.UsesAsyncDesktopLauncher(SelectedProvider, _runtime)
                     && CanStartSelectedProvider())
                StatusText = L("AiCliOpeningDesktop", SelectedProvider.Label);
            else if (reason != AgentStopReason.Disposed)
                RefreshStatusFromProvider();
            NotifyLayoutFlags();
            SessionStopped?.Invoke(reason == AgentStopReason.Replaced, detail);
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Update();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Update);
    }

    private static string FormatProcessExitStatus(string label, int exitCode, string? exitDetail)
    {
        if (!string.IsNullOrWhiteSpace(exitDetail))
            return L("AiCliExitedWithDetail", label, exitCode, exitDetail);

        return L("AiCliExited", label, exitCode);
    }

    private static string FormatExceptionMessage(Exception ex)
    {
        var message = ex.Message?.Trim() ?? ex.GetType().Name;
        if (ex.InnerException is { } inner
            && !string.IsNullOrWhiteSpace(inner.Message)
            && !message.Contains(inner.Message, StringComparison.Ordinal))
        {
            message = $"{message} ({inner.Message.Trim()})";
        }

        if (message.Length > 400)
            message = message[..397] + "…";
        return message;
    }

    /// <summary>Resizes the active embedded ConPTY when the host terminal control changes size.</summary>
    public void ResizeSession(int cols, int rows)
    {
        _controller.Session?.Resize(cols, rows);
        RecordCaptureResize(cols, rows);
    }

    /// <summary>
    /// When JRM_AI_CAPTURE_DIR is set, records the raw ConPTY byte stream of the
    /// embedded session plus a ".resizes" sidecar (byteOffset:COLSxROWS per line) so
    /// rendering bugs can be replayed offline against the terminal emulator.
    /// </summary>
    private void StartRawCaptureIfEnabled(IAgentTerminalSession session)
    {
        var dir = Environment.GetEnvironmentVariable("JRM_AI_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(dir))
            return;

        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"ai-{Environment.ProcessId}-{DateTime.Now:HHmmss-fff}.bin");
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            lock (_captureGate)
            {
                _captureStream?.Dispose();
                _captureStream = stream;
                CaptureFilePath = path;
            }

            session.DataReceived += data =>
            {
                lock (_captureGate)
                {
                    if (_captureStream != stream)
                        return;
                    try
                    {
                        stream.Write(data, 0, data.Length);
                        stream.Flush();
                    }
                    catch
                    {
                        // capture is best-effort diagnostics
                    }
                }
            };
        }
        catch
        {
            // capture is best-effort diagnostics
        }
    }

    private void RecordCaptureResize(int cols, int rows)
    {
        lock (_captureGate)
        {
            if (_captureStream is not { } stream || CaptureFilePath is not { } path)
                return;
            try
            {
                File.AppendAllText(path + ".resizes", $"{stream.Length}:{cols}x{rows}\n");
            }
            catch
            {
                // capture is best-effort diagnostics
            }
        }
    }

    /// <summary>Writes user keystrokes into the embedded ConPTY.</summary>
    public void WriteToSession(byte[] data) => _controller.Session?.Write(data);

    public bool HasEmbeddedSession => _controller.Session is not null || _controller.AcpSession is not null;

    public bool IsDisposed => _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        AgentCliCatalog.ConfigurationChanged -= OnAgentConfigurationChanged;
        await _controller.DisposeAsync();
        _controller.Stopped -= OnStopped;
    }
}
