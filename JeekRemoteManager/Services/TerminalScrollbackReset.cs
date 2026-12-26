using SvcSystems.UI.Terminal;

namespace JeekRemoteManager.Services;

/// <summary>Restores a terminal buffer to one blank viewport with no scrollback.</summary>
public static class TerminalScrollbackReset
{
    public static void Reset(TerminalControlModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var terminal = model.Terminal;
        var buffer = terminal.Buffer;

        terminal.Selection.ClearSelection();
        buffer.Lines.Clear();
        buffer.Resize(terminal.Cols, terminal.Rows);
        buffer.SetCursor(0, 0);
        buffer.ResetScrollRegion();
        model.UpdateDisplay();
    }

    /// <summary>
    /// Releases scrollback line buffers and disposes the terminal model on close.
    /// <c>XTerm.Terminal.Dispose</c> leaves <c>Buffer.Lines</c> allocated, so clearing
    /// after <c>Reset</c> ensures tens of megabytes of <c>BufferCell[]</c> become collectible
    /// immediately even if the enclosing view stays queued in Avalonia's hidden-window
    /// dirty-visual list until the next visible render pass.
    /// </summary>
    public static void Release(TerminalControlModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        try
        {
            var terminal = model.Terminal;
            terminal.Selection.ClearSelection();
            terminal.SwitchToNormalBuffer();
            terminal.Engine.Reset();
            terminal.Buffer.Lines.Clear();
        }
        catch
        {
            // Model may already be disposed during teardown.
        }

        try
        {
            model.Dispose();
        }
        catch
        {
            // Best effort.
        }
    }
}
