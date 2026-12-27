using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;
using JeekTools.Agents.Acp;
using JeekTools.Agents.Avalonia;
using SvcSystems.UI.Terminal;
using XTerm.Buffer;

namespace JeekRemoteManager.Views;

public partial class AgentCliPanelView : UserControl
{
    private static readonly TimeSpan ResizeSettleDebounce = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan OutputFrameInterval = TimeSpan.FromMilliseconds(16);

    private readonly TerminalControlModel _model = new(new TerminalOptions
    {
        Cols = 80,
        Rows = 24,
        // Full-screen agent TUIs repaint themselves; reflow would mix old cells into new frames.
        ReflowOnResize = false,
        // Codex (with --no-alt-screen) relies on host scrollback + scrollbar; Claude/Grok
        // mostly scroll inside their TUI but still benefit from history when on normal buffer.
        Scrollback = 5000,
    });

    private readonly DispatcherTimer _resizeSettleTimer = new()
    {
        Interval = ResizeSettleDebounce,
    };

    private readonly DispatcherTimer _outputFrameTimer = new()
    {
        Interval = OutputFrameInterval,
    };

    // Codex/Claude use SGR dim which this terminal does not paint; rewrite to soft gray.
    private readonly TerminalDimColorFilter _dimColorFilter = new();
    // ConPTY output can split multi-byte UTF-8 across reads; hold back the incomplete tail
    // so the bytes can go straight to the parser without a decode/re-encode round trip.
    private readonly Utf8ChunkAssembler _utf8Assembler = new();
    // Present one completed terminal frame instead of every ConPTY packet in a TUI redraw.
    private readonly TerminalSessionOutputBuffer _sessionOutputBuffer = new();

    private IAgentTerminalSession? _liveSession;
    private Action<byte[]>? _liveSessionDataHandler;
    private AgentCliPanelViewModel? _vm;
    private string? _pendingCliKeyboardCopyText;
    private int _lastSentCols;
    private int _lastSentRows;
    private int _lastFedCursorRow;
    private int _lastFedAbsoluteCursorRow;
    private int _sessionFeedGeneration;
    private long _receivedPacketCount;
    private long _feedBatchCount;
    private long _displayRefreshCount;

    // Sticky host-scroll follow for Codex (--no-alt-screen). IsAtBottom alone is not
    // enough: TerminalControlModel.Send always EnsureCaretIsVisible (mouse tracking
    // moves / presses), and some VT updates also yank YDisp to YBase mid-stream.
    private bool _followOutput = true;
    private int _pinnedYDisp;
    private int _lastObservedYDisp;
    private bool _restoringPinnedScroll;
    private bool _suppressFollowReattach;
    private int _followReattachGate;

    public event EventHandler? CloseRequested;

    public AgentCliPanelView()
    {
        TerminalAppearance.EnsureTerminalThemeLoaded();
        InitializeComponent();

        CliTerm.Model = _model;
        CliTerm.FontSize = 14;
        SyncAcpStrings();
        TerminalTextInputMethodClient.Attach(CliTerm);
        CliTerm.HostHistoryScrolled += NoteUserHostScroll;

        _resizeSettleTimer.Tick += OnResizeSettleTick;
        _outputFrameTimer.Tick += OnOutputFrameTick;

        // Chain after TerminalControl.RefreshFromModel so forced bottom jumps can be undone
        // before the next frame is shown.
        var previousUpdateUi = _model.UpdateUI;
        _model.UpdateUI = () =>
        {
            SyncFollowStateFromViewport();
            previousUpdateUi?.Invoke();
        };

        _model.UserInput += OnModelUserInput;
        _model.SizeChanged += OnModelSizeChanged;

        // Function keys are CLI-level shortcuts. Route F1-F24 from the whole panel
        // so they still reach the embedded process after header interaction.
        AddHandler(InputElement.KeyDownEvent, OnPanelPreviewKeyDown, RoutingStrategies.Tunnel);
        CliTerm.ContextRequested += OnCliContextRequested;
        CliTerm.AddHandler(InputElement.KeyDownEvent, OnCliPreviewKeyDown, RoutingStrategies.Tunnel);
        CliTerm.AddHandler(InputElement.KeyUpEvent, OnCliPreviewKeyUp, RoutingStrategies.Tunnel);
        TerminalHost.SizeChanged += (_, _) =>
            Dispatcher.UIThread.Post(SyncViewportToConPty, DispatcherPriority.Render);

        CliTerm.AddHandler(PointerPressedEvent, (_, _) => FocusCliTerminal(), RoutingStrategies.Tunnel);

        DataContextChanged += OnDataContextChanged;

        // TabControl unloads inactive tabs. Do not tear down ConPTY wiring on Unloaded —
        // the ViewModel session stays alive; re-attach on Loaded.
        Unloaded += (_, _) => _resizeSettleTimer.Stop();
        Loaded += (_, _) =>
        {
            TryReattachEmbeddedSession();
            Dispatcher.UIThread.Post(SyncViewportToConPty, DispatcherPriority.Loaded);
        };
    }

    private void OnOptionsMenuOpening(object? sender, EventArgs e) => _vm?.RefreshSharedOptions();

    /// <summary>Localized AI-options menu labels exposed for Debug MCP verification.</summary>
    public IReadOnlyList<string> OptionsMenuHeaders =>
        (AiOptionsButton.Flyout as MenuFlyout)?.Items
        .OfType<MenuItem>()
        .Select(item => item.Header?.ToString() ?? string.Empty)
        .ToArray() ?? [];

    /// <summary>Diagnostics for Debug MCP (session attach / feed / scroll state).</summary>
    public string DebugOutputStats =>
        $"session={(_liveSession is null ? "no" : "yes")} gen={_sessionFeedGeneration} " +
        $"vmEmbedded={_vm?.HasEmbeddedSession == true} handler={(_liveSessionDataHandler is null ? "no" : "yes")} " +
        $"canScroll={_model.CanScroll} mouseMode={_model.IsMouseModeActive} " +
        $"alt={_model.Terminal.IsAlternateBufferActive} " +
        $"yDisp={_model.ScrollOffset} yBase={_model.MaxScrollback} atBottom={_model.Terminal.Buffer.IsAtBottom} " +
        $"follow={_followOutput} pin={_pinnedYDisp} " +
        $"packets={Interlocked.Read(ref _receivedPacketCount)} batches={Interlocked.Read(ref _feedBatchCount)} " +
        $"refreshes={Interlocked.Read(ref _displayRefreshCount)} pending={_sessionOutputBuffer.PendingPacketCount} " +
        $"fnKeys={DebugForwardedFunctionKeyCount} lastFn={DebugLastForwardedFunctionKey} " +
        $"lastFnHex={DebugLastForwardedFunctionKeyHex}";

    /// <summary>Last panel-forwarded function key, exposed for Debug MCP.</summary>
    public string DebugLastForwardedFunctionKey { get; private set; } = "(none)";

    /// <summary>Last function-key sequence as hexadecimal bytes, exposed for Debug MCP.</summary>
    public string DebugLastForwardedFunctionKeyHex { get; private set; } = "(none)";

    /// <summary>Number of function keys forwarded by the panel-wide route, exposed for Debug MCP.</summary>
    public int DebugForwardedFunctionKeyCount { get; private set; }

    /// <summary>Plain text currently visible in the embedded CLI viewport for Debug MCP.</summary>
    public string DebugVisibleText
    {
        get
        {
            var terminal = _model.Terminal;
            var buffer = terminal.Buffer;
            var firstRow = Math.Max(0, buffer.YDisp);
            var lastRow = Math.Min(buffer.Length, firstRow + terminal.Rows);
            var text = new StringBuilder();

            for (var row = firstRow; row < lastRow; row++)
            {
                if (row > firstRow)
                    text.Append('\n');
                if (buffer.GetLine(row) is { } line)
                    text.Append(line.TranslateToString(true));
            }

            return text.ToString().TrimEnd();
        }
    }

    /// <summary>
    /// Raises a function key from a header control so Debug MCP exercises the
    /// same panel-wide route used when focus is outside the terminal surface.
    /// </summary>
    public bool DebugPressFunctionKeyFromHeader(int functionKeyNumber)
    {
        if (functionKeyNumber is < 1 or > 24)
            return false;

        var e = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = (Key)((int)Key.F1 + functionKeyNumber - 1),
        };
        AiOptionsButton.RaiseEvent(e);
        return e.Handled;
    }

    /// <summary>Rendered AI header height exposed for Debug MCP layout verification.</summary>
    public double DebugHeaderHeight => AiHeader.Bounds.Height;

    /// <summary>Text captured by the last Ctrl+C copy on the CLI terminal, for Debug MCP.</summary>
    public string? DebugLastCliCopiedText { get; private set; }

    /// <summary>Workspace path captured by the last options-menu copy, for Debug MCP.</summary>
    public string? DebugLastCopiedWorkspacePath { get; private set; }

    /// <summary>
    /// Exercises the workspace-copy action without replacing the user's real clipboard.
    /// Debug MCP uses this to verify the exact absolute path handed to Avalonia.
    /// </summary>
    internal string DebugCopyWorkspaceFolder()
    {
        string? copied = null;
        CopyWorkspaceFolderAsync(text =>
        {
            copied = text;
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
        return copied ?? "(none)";
    }

    /// <summary>Hex of the last user-input bytes raised by the CLI terminal, for Debug MCP.</summary>
    public string DebugLastCliUserInputHex { get; private set; } = "(none)";

    /// <summary>Feeds text straight into the CLI terminal buffer for Debug MCP tests.</summary>
    internal void DebugFeedCliText(string text) => _model.Feed(text);

    /// <summary>
    /// Raises the real Ctrl+C key route on the CLI terminal so Debug MCP can verify
    /// copy-and-swallow behavior. With <paramref name="selectVisibleText"/> the first
    /// visible line is selected first (Ctrl+C copies and is handled); without it
    /// Ctrl+C is still swallowed so an accidental interrupt never kills the embedded CLI.
    /// </summary>
    public string DebugPressCtrlCOnCli(bool selectVisibleText)
    {
        if (selectVisibleText)
        {
            var buffer = _model.Terminal.Buffer;
            _model.Terminal.Selection.StartSelection(0, buffer.YDisp, XTerm.Selection.SelectionMode.Normal);
            _model.Terminal.Selection.UpdateSelection(Math.Max(1, _model.Terminal.Cols - 1), buffer.YDisp);
        }
        else
        {
            _model.ClearSelection();
        }

        DebugLastCliCopiedText = null;
        DebugLastCliUserInputHex = "(none)";

        RaiseCliKey(InputElement.KeyDownEvent, Key.LeftCtrl, KeyModifiers.Control);
        var copyEvent = RaiseCliKey(InputElement.KeyDownEvent, Key.C, KeyModifiers.Control);
        RaiseCliKey(InputElement.KeyUpEvent, Key.LeftCtrl, KeyModifiers.None);

        return $"handled={copyEvent.Handled} copiedText={DebugLastCliCopiedText ?? "(none)"} " +
               $"userInputHex={DebugLastCliUserInputHex}";
    }

    private KeyEventArgs RaiseCliKey(RoutedEvent<KeyEventArgs> routedEvent, Key key, KeyModifiers modifiers)
    {
        var e = new KeyEventArgs
        {
            RoutedEvent = routedEvent,
            Key = key,
            KeyModifiers = modifiers,
        };
        CliTerm.RaiseEvent(e);
        return e;
    }

    /// <summary>Exercises Codex host-history wheel routing through Debug MCP.</summary>
    public string DebugScrollHostWheel(double deltaY)
    {
        var before = _model.ScrollOffset;
        var handled = CliTerm.ScrollHostHistory(new Vector(0, deltaY));
        if (handled)
            NoteUserHostScroll();
        return
            $"handled={handled} deltaY={deltaY:0.##} before={before} after={_model.ScrollOffset} " +
            $"max={_model.MaxScrollback} alt={_model.Terminal.IsAlternateBufferActive} " +
            $"mouseMode={_model.IsMouseModeActive} atBottom={_model.Terminal.Buffer.IsAtBottom} " +
            $"follow={_followOutput} pin={_pinnedYDisp}";
    }

    /// <summary>
    /// Opens this tab's generated workspace in Explorer. It holds AGENTS.md and the project MCP
    /// configs, and lives under %LOCALAPPDATA% where the user would otherwise have to go looking
    /// for it — from here they can open it in whatever editor they like.
    /// </summary>
    private void OnOpenWorkspaceFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
            return;

        try
        {
            WindowsAgentLauncher.OpenFolder(_vm.WorkingDirectory);
        }
        catch (Exception ex)
        {
            _vm.StatusText = string.Format(Localizer.Get("StatusOpenFolderFailed"), ex.Message);
        }
    }

    /// <summary>Copies this tab's generated workspace path to the system clipboard.</summary>
    private async void OnCopyWorkspaceFolderClick(object? sender, RoutedEventArgs e) =>
        await CopyWorkspaceFolderAsync();

    private async Task CopyWorkspaceFolderAsync(Func<string, Task>? clipboardWriter = null)
    {
        if (_vm is null)
            return;

        try
        {
            var workspace = WindowsAgentLauncher.WorkspacePath(_vm.WorkingDirectory);
            if (clipboardWriter is not null)
            {
                await clipboardWriter(workspace);
            }
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(workspace);
            }
            else
            {
                throw new InvalidOperationException(Localizer.Get("StatusClipboardUnavailable"));
            }

            DebugLastCopiedWorkspacePath = workspace;
            _vm.StatusText = string.Format(Localizer.Get("AiWorkspaceFolderCopied"), workspace);
        }
        catch (Exception ex)
        {
            _vm.StatusText = string.Format(Localizer.Get("AiCopyWorkspaceFolderFailed"), ex.Message);
        }
    }

    /// <summary>
    /// Opens the dialog that writes this connection's MCP entry into a project folder.
    /// </summary>
    private void OnWriteToProjectClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null
            || TopLevel.GetTopLevel(this) is not Window owner
            || owner.DataContext is not MainWindowViewModel settings)
        {
            return;
        }

        _ = McpProjectLinkDialog.ShowConnectionAsync(owner, _vm, settings);
    }

    private async void OnConfigureAgentsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        await ShowAgentConfigDialogAsync(owner, _vm?.SelectedProvider?.Id);
    }

    internal static async Task<bool> ShowAgentConfigDialogAsync(Window owner, string? initialProviderId = null)
    {
        var isZh = Localizer.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
        var (baseline, t3Ids) = JeekTools.Agents.Windows.WindowsAgents.LoadBaseline(discoverT3Acp: true);
        var saved = await AgentConfigDialog.ShowAsync(
            owner,
            store: AgentCliCatalog.SharedStore,
            baseline: baseline,
            t3ProviderIds: t3Ids,
            defaultDiscoverT3Acp: true,
            resolveDetectedPath: AgentCliCatalog.ResolveDetectedExecutablePath,
            strings: isZh ? AgentConfigStrings.ZhCn : AgentConfigStrings.English,
            initialProviderId: initialProviderId);

        if (saved)
            AgentCliCatalog.InvalidateRuntime();

        return saved;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    public void SetFontSize(double size)
    {
        CliTerm.FontSize = size;
        AcpChat.ChatFontSize = Math.Clamp(size - 1, 11, 20);
        Dispatcher.UIThread.Post(SyncViewportToConPty, DispatcherPriority.Render);
    }

    public void SetFontFamily(FontFamily family)
    {
        CliTerm.FontFamily = family;
        AcpChat.MonoFontFamily = family;
        Dispatcher.UIThread.Post(SyncViewportToConPty, DispatcherPriority.Render);
    }

    /// <summary>Repaints the CLI terminal after the color scheme resources changed.</summary>
    public void RefreshTerminalColors() => TerminalAppearance.RefreshRendering(CliTerm);

    /// <summary>Drops cached shaped-text runs without repainting.</summary>
    public void ClearRenderCache() => TerminalAppearance.ClearRenderCache(CliTerm);

    /// <summary>
    /// Releases timers, output buffers, render caches and the XTerm scrollback buffer when
    /// the panel is torn down. Safe to call multiple times.
    /// </summary>
    public void ReleaseResources()
    {
        _resizeSettleTimer.Stop();
        _outputFrameTimer.Stop();
        _sessionOutputBuffer.Clear();
        _dimColorFilter.Reset();
        _utf8Assembler.Reset();
        UnhookSession();
        AcpChat.ReleaseResources();
        DataContext = null;
        TerminalAppearance.ClearRenderCache(CliTerm);
        CliTerm.ClearValue(TerminalControl.ModelProperty);
        TerminalScrollbackReset.Release(_model);
    }

    public double TerminalFontSize => CliTerm.FontSize;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.SessionStarted -= OnSessionStarted;
            _vm.AcpSessionStarted -= OnAcpSessionStarted;
            _vm.SessionStopped -= OnSessionStopped;
            _vm.LocalizationRefreshed -= SyncAcpStrings;
            _vm.GetViewportSize = null;
            UnhookSession();
            AcpChat.AttachSession(null);
        }

        _vm = DataContext as AgentCliPanelViewModel;
        if (_vm is null)
            return;

        _vm.GetViewportSize = ReadViewportSize;
        _vm.SessionStarted += OnSessionStarted;
        _vm.AcpSessionStarted += OnAcpSessionStarted;
        _vm.SessionStopped += OnSessionStopped;
        _vm.LocalizationRefreshed += SyncAcpStrings;
        SyncAcpStrings();
        if (_vm.EmbeddedAcpSession is { } acpSession)
            AcpChat.AttachSession(acpSession);
    }

    private void SyncAcpStrings()
    {
        var isZh = Localizer.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
        AcpChat.Strings = isZh ? AcpChatStrings.ZhCn : AcpChatStrings.English;
    }

    private (int Cols, int Rows) ReadViewportSize()
    {
        var cols = Math.Max(20, _model.Terminal.Cols);
        var rows = Math.Max(5, _model.Terminal.Rows);
        if ((cols <= 20 || rows <= 5) && TerminalHost.Bounds is { Width: > 1, Height: > 1 } bounds)
        {
            var cellW = Math.Max(CliTerm.FontSize * 0.6, 6);
            var cellH = Math.Max(CliTerm.FontSize * 1.4, 10);
            cols = Math.Max(20, (int)(bounds.Width / cellW));
            rows = Math.Max(5, (int)(bounds.Height / cellH));
        }

        return (cols, rows);
    }

    private void OnModelSizeChanged(object? sender, TerminalSizeChangedEventArgs e)
    {
        RepairBufferAfterResize(e.Rows);
        ScheduleResizeSettle();
    }

    private void SyncViewportToConPty()
    {
        if (_vm is null || !_vm.HasEmbeddedSession)
            return;

        var (_, rows) = ReadViewportSize();
        RepairBufferAfterResize(rows);
        ScheduleResizeSettle();
    }

    /// <summary>
    /// Sends a size to ConPTY. Intermediate sizes during a drag must NOT be sent here:
    /// conhost replies to every resize with a full-screen repaint composed for that
    /// size, and those bytes arrive after the local model has already moved to a newer
    /// size — rows then re-wrap and each repaint scrolls a screenful of stale lines
    /// into scrollback ("split screen" during Codex streaming). Callers debounce via
    /// <see cref="ScheduleResizeSettle"/> so only the settled size reaches ConPTY;
    /// the sole immediate call is the initial sizing in AttachLiveSession.
    /// </summary>
    private void ApplyConPtyResizeNow(int cols, int rows)
    {
        if (_vm is null || !_vm.HasEmbeddedSession)
            return;

        cols = Math.Max(20, cols);
        rows = Math.Max(5, rows);
        if (cols == _lastSentCols && rows == _lastSentRows)
            return;

        _lastSentCols = cols;
        _lastSentRows = rows;
        _vm.ResizeSession(cols, rows);
        SanitizeWideCharactersAtEdges();
        try { CliTerm.InvalidateVisual(); } catch { /* ignore */ }
    }

    private void ScheduleResizeSettle()
    {
        if (_vm is null || !_vm.HasEmbeddedSession)
            return;

        _resizeSettleTimer.Stop();
        _resizeSettleTimer.Start();
    }

    private void OnResizeSettleTick(object? sender, EventArgs e)
    {
        _resizeSettleTimer.Stop();
        if (_vm is null || !_vm.HasEmbeddedSession)
            return;

        var (cols, rows) = ReadViewportSize();
        ApplyConPtyResizeNow(cols, rows);
        SanitizeWideCharactersAtEdges();
        RefreshLocalDisplay();
    }

    private void RefreshLocalDisplay()
    {
        try
        {
            _model.UpdateDisplay();
            CliTerm.InvalidateVisual();
            TerminalHost.InvalidateVisual();
        }
        catch
        {
            // Control may be tearing down.
        }
    }

    private void SanitizeWideCharactersAtEdges()
    {
        try
        {
            var terminal = _model.Terminal;
            var buffer = terminal.Buffer;
            var cols = terminal.Cols;
            var rows = terminal.Rows;
            if (cols <= 0 || rows <= 0)
                return;

            var space = BufferCell.Space;
            for (var row = 0; row < rows; row++)
            {
                var line = buffer.GetLine(buffer.YDisp + row);
                if (line is null || line.Length < 1)
                    continue;

                var limit = Math.Min(cols, line.Length);
                if (line[0].Width == 0)
                    line[0] = space;
                if (limit >= 1 && line[limit - 1].Width >= 2)
                    line[limit - 1] = space;
                if (limit >= 2 && line[limit - 1].Width == 0 && line[limit - 2].Width < 2)
                    line[limit - 1] = space;
            }
        }
        catch
        {
            // Buffer may be mid-mutation.
        }
    }

    private void RepairBufferAfterResize(int newRows)
    {
        var terminal = _model.Terminal;
        if (terminal.IsAlternateBufferActive || terminal.Buffer.ScrollTop != 0)
        {
            SanitizeWideCharactersAtEdges();
            return;
        }

        if (TerminalBufferResizeRepair.TryRepair(
                terminal.Buffer,
                _lastFedAbsoluteCursorRow,
                _lastFedCursorRow,
                newRows))
        {
            try { _model.UpdateDisplay(); } catch { /* ignore */ }
        }

        SanitizeWideCharactersAtEdges();
    }

    private void RecordCursorRow()
    {
        var buffer = _model.Terminal.Buffer;
        _lastFedCursorRow = buffer.Y;
        _lastFedAbsoluteCursorRow = buffer.YBase + buffer.Y;
    }

    private void OnSessionStarted(IAgentTerminalSession session) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null || !_vm.IsCurrentSession(session))
                return;
            AcpChat.AttachSession(null);
            AttachLiveSession(session, clearDisplay: true);
        });

    private void OnAcpSessionStarted(IAgentAcpSession session) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null || !_vm.IsCurrentAcpSession(session))
                return;
            UnhookSession();
            AcpChat.AttachSession(session);
            AcpChat.FocusInput();
        });

    private void OnSessionStopped(bool replaced, string? exitDetail)
    {
        var ownerVm = _vm;
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null || !ReferenceEquals(_vm, ownerVm))
                return;
            // Ignore delayed stop callbacks once a newer live session is already attached.
            if (_liveSession is { } currentLive && _vm.IsCurrentSession(currentLive))
                return;
            if (_vm.EmbeddedAcpSession is null)
                AcpChat.AttachSession(null);

            _resizeSettleTimer.Stop();
            // Drain any packets still buffered for this generation before we unhook.
            if (_liveSession is { } live)
                DrainSessionOutput(live, _sessionFeedGeneration);
            var hadLiveOutput = Interlocked.Read(ref _receivedPacketCount) > 0;
            UnhookSession();
            try
            {
                _model.Feed("\u001b[?1049l\u001b[0m");
                TerminalScrollbackReset.Reset(_model);
                if (replaced)
                {
                    _model.Feed("\u001b[2J\u001b[H");
                }
                else
                {
                    // Early-exit CLIs often die before DataReceived is wired; surface the
                    // captured plain-text error so the user can see why start failed.
                    if (!hadLiveOutput && !string.IsNullOrWhiteSpace(exitDetail))
                    {
                        var safe = exitDetail.Replace("\u001b", "", StringComparison.Ordinal);
                        _model.Feed("\r\n\u001b[31m" + safe + "\u001b[0m\r\n");
                    }

                    _model.Feed("\r\n\u001b[33m[session ended]\u001b[0m\r\n");
                }

                _model.EnsureCaretIsVisible();
                RecordCursorRow();
                RefreshLocalDisplay();
            }
            catch
            {
                // control may be tearing down
            }
        });
    }

    private void TryReattachEmbeddedSession()
    {
        if (_vm?.EmbeddedAcpSession is { } acpSession)
            AcpChat.AttachSession(acpSession);

        if (_vm?.EmbeddedSession is not { } session)
            return;

        if (ReferenceEquals(_liveSession, session) && _liveSessionDataHandler is not null)
            return;

        AttachLiveSession(session, clearDisplay: false);
    }

    private void AttachLiveSession(IAgentTerminalSession session, bool clearDisplay)
    {
        UnhookSession();

        if (clearDisplay)
        {
            _dimColorFilter.Reset();
            _utf8Assembler.Reset();
            _sessionOutputBuffer.Clear();
            Interlocked.Exchange(ref _receivedPacketCount, 0);
            Interlocked.Exchange(ref _feedBatchCount, 0);
            Interlocked.Exchange(ref _displayRefreshCount, 0);
            _followOutput = true;
            _pinnedYDisp = 0;
            _lastObservedYDisp = 0;
            _suppressFollowReattach = false;
            try
            {
                _model.Feed("\u001bc\u001b[?1049l\u001b[2J\u001b[H\u001b[0m");
                TerminalScrollbackReset.Reset(_model);
                _model.EnsureCaretIsVisible();
                RecordCursorRow();
                RefreshLocalDisplay();
            }
            catch
            {
                // control may be tearing down
            }
        }

        _liveSession = session;
        _sessionFeedGeneration++;
        var feedGeneration = _sessionFeedGeneration;
        void Handler(byte[] data) => OnSessionData(data, session, feedGeneration);
        _liveSessionDataHandler = Handler;
        session.DataReceived += Handler;

        _lastSentCols = 0;
        _lastSentRows = 0;
        var (cols, rows) = ReadViewportSize();
        ApplyConPtyResizeNow(cols, rows);
        ScheduleResizeSettle();
        if (clearDisplay)
            FocusCliTerminal();
    }

    private void OnSessionData(byte[] data, IAgentTerminalSession session, int feedGeneration)
    {
        if (data.Length == 0)
            return;

        Interlocked.Increment(ref _receivedPacketCount);
        if (!_sessionOutputBuffer.Append(data, feedGeneration))
            return;

        // Start a one-frame window on the UI thread. Cursor moves and text replacement
        // sequences emitted during that window are then presented atomically.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (ReferenceEquals(_liveSession, session)
                    && feedGeneration == _sessionFeedGeneration
                    && !_outputFrameTimer.IsEnabled)
                {
                    _outputFrameTimer.Start();
                }
            },
            DispatcherPriority.Background);
    }

    private void OnOutputFrameTick(object? sender, EventArgs e)
    {
        _outputFrameTimer.Stop();
        if (_liveSession is not { } session)
        {
            _sessionOutputBuffer.Clear();
            return;
        }

        DrainSessionOutput(session, _sessionFeedGeneration);
    }

    private void DrainSessionOutput(IAgentTerminalSession session, int feedGeneration)
    {
        var data = _sessionOutputBuffer.Drain(feedGeneration);
        if (data.Length == 0
            || feedGeneration != _sessionFeedGeneration
            || !ReferenceEquals(_liveSession, session))
            return;

        try
        {
            var filtered = _dimColorFilter.Process(data);
            if (filtered.Count == 0)
                return;

            Interlocked.Increment(ref _feedBatchCount);
            FeedPreservingUserScroll(filtered);
        }
        catch
        {
            // control may be tearing down
        }
    }

    /// <summary>
    /// Feed VT bytes without yanking the viewport back to the bottom when the user has
    /// scrolled up (TerminalControlModel.Feed always EnsureCaretIsVisible when it was at
    /// bottom at the start of the call — continuous Codex output then fights the scrollbar).
    /// Uses sticky <see cref="_followOutput"/> so mouse-tracking Send() jumps and mid-feed
    /// YDisp snaps cannot re-attach follow until the user returns to the bottom.
    /// </summary>
    private void FeedPreservingUserScroll(ArraySegment<byte> data)
    {
        var terminal = _model.Terminal;
        SyncFollowStateFromViewport();
        var followBottom = _followOutput;
        var pinnedYDisp = _pinnedYDisp;

        var feed = _utf8Assembler.Append(data);
        if (feed.Count == 0)
            return;

        // Feed the parser directly. TerminalControlModel.Feed performs its own display
        // update before this method restores scroll position, exposing intermediate Codex
        // cursor locations and then causing another refresh below.
        terminal.Feed(feed.Array!, feed.Count);

        if (followBottom)
        {
            _model.EnsureCaretIsVisible();
            _pinnedYDisp = terminal.Buffer.YDisp;
        }
        else
        {
            ApplyPinnedScroll(pinnedYDisp);
        }

        _model.UpdateDisplay();
        Interlocked.Increment(ref _displayRefreshCount);
        RecordCursorRow();
    }

    private void OnModelUserInput(object? sender, TerminalUserInputEventArgs e)
    {
        var data = e.Data.ToArray();

        // Model.Send always EnsureCaretIsVisible before raising UserInput. Mouse-tracking
        // sequences (Codex keeps mouse mode on) must not steal the host scroll position.
        if (IsTerminalMouseTrackingSequence(data))
        {
            if (!_followOutput)
            {
                _suppressFollowReattach = true;
                if (ApplyPinnedScroll(_pinnedYDisp))
                    _model.UpdateDisplay();
            }
        }
        else
        {
            // Keypress / paste: resume following live output.
            _followOutput = true;
            _pinnedYDisp = _model.ScrollOffset;
            _lastObservedYDisp = _pinnedYDisp;
            _suppressFollowReattach = false;
        }

        DebugLastCliUserInputHex = Convert.ToHexString(data);
        _vm?.WriteToSession(data);
    }

    /// <summary>
    /// Keeps sticky follow in sync with host scrollbar / wheel changes.
    /// </summary>
    private void SyncFollowStateFromViewport()
    {
        if (_model.Terminal.IsAlternateBufferActive || _restoringPinnedScroll)
            return;

        var yDisp = _model.Terminal.Buffer.YDisp;
        var yBase = _model.Terminal.Buffer.YBase;
        var atBottom = yDisp >= yBase;

        if (!atBottom)
        {
            _followOutput = false;
            _pinnedYDisp = yDisp;
            _lastObservedYDisp = yDisp;
            _suppressFollowReattach = false;
            return;
        }

        // At bottom. Intentional scrollbar/wheel return-to-bottom is accepted on a deferred
        // gate so mouse-tracking Send (EnsureCaretIsVisible) can cancel it and restore pin.
        if (!_followOutput)
        {
            if (_lastObservedYDisp < yBase && yDisp >= yBase)
            {
                var gate = ++_followReattachGate;
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (gate != _followReattachGate)
                            return;
                        if (_suppressFollowReattach)
                        {
                            _suppressFollowReattach = false;
                            if (ApplyPinnedScroll(_pinnedYDisp))
                                _model.UpdateDisplay();
                            return;
                        }

                        if (_model.Terminal.Buffer.IsAtBottom)
                        {
                            _followOutput = true;
                            _pinnedYDisp = _model.Terminal.Buffer.YDisp;
                            _lastObservedYDisp = _pinnedYDisp;
                        }
                    },
                    DispatcherPriority.Input);
            }

            _lastObservedYDisp = yDisp;
            return;
        }

        _pinnedYDisp = yDisp;
        _lastObservedYDisp = yDisp;
    }

    private void NoteUserHostScroll()
    {
        _followOutput = _model.Terminal.Buffer.IsAtBottom;
        _pinnedYDisp = _model.ScrollOffset;
        _lastObservedYDisp = _pinnedYDisp;
        _suppressFollowReattach = false;
    }

    private bool ApplyPinnedScroll(int pinnedYDisp)
    {
        if (_model.Terminal.IsAlternateBufferActive)
            return false;

        var buffer = _model.Terminal.Buffer;
        var target = Math.Clamp(pinnedYDisp, 0, Math.Max(buffer.YBase, 0));
        if (buffer.YDisp == target)
        {
            _pinnedYDisp = target;
            _lastObservedYDisp = target;
            return false;
        }

        _restoringPinnedScroll = true;
        try
        {
            buffer.ScrollToLine(target);
            _pinnedYDisp = target;
            _lastObservedYDisp = target;
            return true;
        }
        finally
        {
            _restoringPinnedScroll = false;
        }
    }

    private static bool IsTerminalMouseTrackingSequence(ReadOnlySpan<byte> data)
    {
        // SGR mouse: CSI < ... M/m  |  X10/UTF8 mouse: CSI M ...
        if (data.Length >= 3 && data[0] == 0x1b && data[1] == '[')
        {
            if (data[2] == (byte)'<')
                return true;
            if (data[2] == (byte)'M')
                return true;
        }

        return false;
    }

    private void UnhookSession()
    {
        if (_liveSession is not null && _liveSessionDataHandler is not null)
        {
            try { _liveSession.DataReceived -= _liveSessionDataHandler; }
            catch { /* ignore */ }
        }

        _liveSessionDataHandler = null;
        _liveSession = null;
        _sessionFeedGeneration++;
        _resizeSettleTimer.Stop();
        _outputFrameTimer.Stop();
        _sessionOutputBuffer.Clear();
    }

    public void FocusCliTerminal() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (AcpChat.IsVisible)
                AcpChat.FocusInput();
            else if (CliTerm.IsVisible)
                CliTerm.Focus();
        }, DispatcherPriority.Input);

    internal void DebugShowCliTerminalForTabFocusProbe() =>
        CliTerm.IsVisible = true;

    public void NotifyHostLayoutChanged() =>
        Dispatcher.UIThread.Post(SyncViewportToConPty, DispatcherPriority.Loaded);

    private async void OnCliContextRequested(object? sender, TerminalContextRequestedEventArgs e)
    {
        try
        {
            if (e.HasSelection)
            {
                await CopyCliSelectionToClipboardAsync(e.SelectedText);
                _model.ClearSelection();
                return;
            }

            await PasteCliFromClipboardAsync();
        }
        catch
        {
            // Clipboard access can fail when locked by another process.
        }
    }

    private async void OnCliPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // The terminal clears the selection when a modifier key reaches it, so
        // capture the selected text while it still exists (same as TerminalView).
        if (CliTerm.HasSelection && IsCliCopyGestureKey(e.Key))
            _pendingCliKeyboardCopyText = GetCliSelectionText(CliTerm.SelectedText);

        if (IsCliPasteGesture(e))
        {
            e.Handled = true;
            _pendingCliKeyboardCopyText = null;
            try { await PasteCliFromClipboardAsync(); }
            catch { /* best-effort clipboard paste */ }
            return;
        }

        if (!IsCliCopyGesture(e))
            return;

        // Ctrl+C never reaches the embedded CLI — an accidental interrupt could
        // kill it. It copies when text is selected and is swallowed otherwise.
        e.Handled = true;

        var text = CliTerm.HasSelection
            ? GetCliSelectionText(CliTerm.SelectedText)
            : _pendingCliKeyboardCopyText;
        if (string.IsNullOrEmpty(text))
            return;

        _pendingCliKeyboardCopyText = null;
        DebugLastCliCopiedText = text;
        _model.ClearSelection();
        try { await SetCliClipboardTextAsync(text); }
        catch { /* best-effort clipboard copy */ }
    }

    private void OnCliPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
            _pendingCliKeyboardCopyText = null;
    }

    private void OnPanelPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled
            || _vm?.HasEmbeddedSession != true
            || !CliTerm.IsVisible)
        {
            return;
        }

        if (!TerminalFunctionKeySequence.TryEncode(
                e.Key,
                e.KeyModifiers,
                out var functionKeyNumber,
                out var sequence))
        {
            return;
        }

        e.Handled = true;
        DebugForwardedFunctionKeyCount++;
        DebugLastForwardedFunctionKey = $"F{functionKeyNumber}+{e.KeyModifiers}";
        DebugLastForwardedFunctionKeyHex = Convert.ToHexString(Encoding.ASCII.GetBytes(sequence));
        _model.Send(sequence);
        FocusCliTerminal();
    }

    private async Task PasteCliFromClipboardAsync()
    {
        if (_vm is null || !_vm.HasEmbeddedSession || !CliTerm.IsVisible)
            return;

        if (!CliTerm.IsFocused)
            CliTerm.Focus();

        await CliTerm.PasteFromClipboardAsync();
    }

    private Task CopyCliSelectionToClipboardAsync(string selectedText)
    {
        var text = GetCliSelectionText(selectedText);
        return string.IsNullOrEmpty(text)
            ? Task.CompletedTask
            : SetCliClipboardTextAsync(text);
    }

    private string? GetCliSelectionText(string? selectedText) =>
        TerminalClipboardText.BuildSelectedTextWithoutSoftWraps(_model.Terminal) ?? selectedText;

    private Task SetCliClipboardTextAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        return clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
    }

    private static bool IsCliPasteGesture(KeyEventArgs e) =>
        e.Key == Key.V
        && e.KeyModifiers.HasFlag(KeyModifiers.Control)
        && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);

    private static bool IsCliCopyGesture(KeyEventArgs e) =>
        e.Key == Key.C
        && e.KeyModifiers.HasFlag(KeyModifiers.Control)
        && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);

    private static bool IsCliCopyGestureKey(Key key) =>
        key is Key.C or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift;
}
