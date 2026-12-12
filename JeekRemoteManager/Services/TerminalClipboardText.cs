using System;
using System.Text;
using SvcSystems.UI.Terminal;

namespace JeekRemoteManager.Services;

public static class TerminalClipboardText
{
    public static string? BuildSelectedTextWithoutSoftWraps(Terminal terminal)
    {
        var selection = terminal.Selection;
        if (!selection.HasSelection)
            return null;

        var buffer = terminal.Buffer;
        var bufferLength = buffer.Length;
        if (bufferLength <= 0)
            return null;

        // Selections almost always intersect the visible viewport. Probe the viewport first
        // and expand contiguously upward/downward so copying from a 200k-line scrollback is
        // O(selected rows) rather than scanning every line from row 0.
        var viewportStart = Math.Clamp(buffer.YDisp, 0, bufferLength);
        var viewportEnd = Math.Clamp(buffer.YDisp + Math.Max(terminal.Rows, 1), viewportStart, bufferLength);
        var seedRow = FindAnySelectedRow(terminal, viewportStart, viewportEnd);

        int startRow;
        int endRow;
        if (seedRow >= 0)
        {
            startRow = ExpandSelectionBoundary(terminal, seedRow, step: -1, limitExclusive: -1);
            endRow = ExpandSelectionBoundary(terminal, seedRow, step: 1, limitExclusive: bufferLength);
        }
        else
        {
            // Fallback when the user scrolled completely away from the selection.
            seedRow = FindAnySelectedRow(terminal, 0, viewportStart);
            if (seedRow < 0)
                seedRow = FindAnySelectedRow(terminal, viewportEnd, bufferLength);
            if (seedRow < 0)
                return null;

            startRow = seedRow;
            endRow = ExpandSelectionBoundary(terminal, seedRow, step: 1, limitExclusive: bufferLength);
        }

        var sb = new StringBuilder();
        var previousSelectedRow = -1;
        var hasSelectedRow = false;

        for (var y = startRow; y <= endRow; y++)
        {
            var line = buffer.GetLine(y);
            if (line is null)
                continue;

            if (!TryGetSelectedColumns(line, y - buffer.YDisp, selection, out var firstSelectedColumn, out var lastSelectedColumn))
            {
                if (hasSelectedRow && line.Length > 0)
                    break;
                continue;
            }

            if (hasSelectedRow)
            {
                var continuesSoftWrappedLine = line.IsWrapped && y == previousSelectedRow + 1;
                if (!continuesSoftWrappedLine)
                    sb.Append("\r\n");
            }

            sb.Append(line.TranslateToString(false, firstSelectedColumn, lastSelectedColumn + 1));

            hasSelectedRow = true;
            previousSelectedRow = y;
        }

        return hasSelectedRow ? sb.ToString() : null;
    }

    private static int FindAnySelectedRow(Terminal terminal, int fromInclusive, int toExclusive)
    {
        var buffer = terminal.Buffer;
        var selection = terminal.Selection;
        for (var y = fromInclusive; y < toExclusive; y++)
        {
            var line = buffer.GetLine(y);
            if (line is null || line.Length == 0)
                continue;

            if (RowHasSelection(line, y - buffer.YDisp, selection))
                return y;
        }

        return -1;
    }

    private static int ExpandSelectionBoundary(Terminal terminal, int seedRow, int step, int limitExclusive)
    {
        var buffer = terminal.Buffer;
        var selection = terminal.Selection;
        var boundary = seedRow;
        for (var y = seedRow + step; y != limitExclusive; y += step)
        {
            var line = buffer.GetLine(y);
            if (line is null || line.Length == 0)
                continue;

            if (!RowHasSelection(line, y - buffer.YDisp, selection))
                break;

            boundary = y;
        }

        return boundary;
    }

    private static bool RowHasSelection(
        XTerm.Buffer.BufferLine line,
        int viewportY,
        XTerm.Selection.SelectionManager selection)
    {
        // Fast check on row endpoints covers all full-line and multi-line middle rows in O(1).
        if (selection.IsCellSelected(0, viewportY) || selection.IsCellSelected(line.Length - 1, viewportY))
            return true;

        for (var x = 1; x < line.Length - 1; x++)
        {
            if (selection.IsCellSelected(x, viewportY))
                return true;
        }

        return false;
    }

    private static bool TryGetSelectedColumns(
        XTerm.Buffer.BufferLine line,
        int viewportY,
        XTerm.Selection.SelectionManager selection,
        out int firstSelectedColumn,
        out int lastSelectedColumn)
    {
        firstSelectedColumn = -1;
        lastSelectedColumn = -1;

        for (var x = 0; x < line.Length; x++)
        {
            if (!selection.IsCellSelected(x, viewportY))
                continue;

            if (firstSelectedColumn < 0)
                firstSelectedColumn = x;
            lastSelectedColumn = x;
        }

        return firstSelectedColumn >= 0;
    }
}
