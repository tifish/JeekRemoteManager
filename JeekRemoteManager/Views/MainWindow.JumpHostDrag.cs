using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Views;

public partial class MainWindow
{
    private bool TryFindJumpHostDropTarget(Point position, out Border zone, out IJumpHostDropTarget editor)
    {
        zone = null!;
        editor = null!;
        if (!EditorTab.IsSelected || EditorTab.Content is not Visual editorRoot)
            return false;

        foreach (var candidate in editorRoot.GetVisualDescendants().OfType<Border>())
        {
            if (!Equals(candidate.Tag, "jump-host-drop")
                || candidate.DataContext is not IJumpHostDropTarget targetEditor
                || !candidate.IsEffectivelyVisible
                || !IsPointInsideClippedVisual(candidate, position))
            {
                continue;
            }

            zone = candidate;
            editor = targetEditor;
            return true;
        }

        return false;
    }

    private bool IsPointInsideClippedVisual(Visual target, Point windowPoint)
    {
        if (target.Bounds.Width <= 0 || target.Bounds.Height <= 0)
            return false;

        var topLeft = target.TranslatePoint(default, this);
        if (topLeft is null)
            return false;

        var rect = new Rect(topLeft.Value, target.Bounds.Size);
        for (var ancestor = target.GetVisualParent();
             ancestor is not null && !ReferenceEquals(ancestor, this);
             ancestor = ancestor.GetVisualParent())
        {
            if (!ancestor.ClipToBounds)
                continue;

            var ancestorTopLeft = ancestor.TranslatePoint(default, this);
            if (ancestorTopLeft is null)
                return false;

            rect = rect.Intersect(new Rect(ancestorTopLeft.Value, ancestor.Bounds.Size));
            if (rect.Width <= 0 || rect.Height <= 0)
                return false;
        }

        return rect.Contains(windowPoint);
    }

    private string ValidateJumpHostNodes(IJumpHostDropTarget editor, IReadOnlyList<TreeNodeViewModel> sources, out string path)
    {
        path = "";
        if (sources.Count != 1)
            return Localizer.Get("JumpHostDropSingle");
        if (sources[0] is not { IsRecent: false, Connection.IsSsh: true } source
            || DataContext is not MainWindowViewModel vm)
            return Localizer.Get("JumpHostDropSshOnly");
        var relative = Path.GetRelativePath(vm.RootPath, source.FullPath);
        if (!relative.EndsWith(ConnectionStore.FileExtension, System.StringComparison.OrdinalIgnoreCase))
            return Localizer.Get("JumpHostDropSshOnly");
        path = relative[..^ConnectionStore.FileExtension.Length].Replace('\\', '/');
        return editor.ValidateJumpHostDrop(path);
    }

    private bool TryDropJumpHost(IReadOnlyList<TreeNodeViewModel> sources, Point position)
    {
        if (!TryFindJumpHostDropTarget(position, out _, out var editor))
            return false;
        var error = ValidateJumpHostNodes(editor, sources, out var path);
        if (error.Length > 0)
            editor.ReportJumpHostDropError(error);
        else
            editor.TrySetJumpHostFromTree(path);
        return true;
    }

    private void SetJumpHostDropTarget(Border? zone)
    {
        if (ReferenceEquals(_jumpHostDropTarget, zone))
            return;
        if (_jumpHostDropTarget is { } previous)
        {
            previous.Classes.Remove("drop-valid");
            previous.Classes.Remove("drop-invalid");
            previous.Cursor = Cursor.Default;
        }
        _jumpHostDropTarget = zone;
    }

    private void OnClearJumpHostClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: IJumpHostDropTarget editor })
        {
            editor.ClearJumpHost();
        }
    }

    /// <summary>Drives the real routed pointer handlers in an isolated Debug MCP window.</summary>
    internal (bool EditorPreserved, bool ValidHighlight, bool InvalidHighlight) DebugDragTreeNode(
        TreeNodeViewModel source, Point destination, bool move = true, bool expander = false)
    {
        Tree.ScrollIntoView(source);
        Tree.UpdateLayout();
        var item = Tree.ContainerFromItem(source) as ListBoxItem
            ?? Tree.GetVisualDescendants().OfType<ListBoxItem>()
                .First(control => ReferenceEquals(control.DataContext, source));
        var eventSource = expander ? (Control)item.GetVisualDescendants().OfType<ToggleButton>().First() : item;
        var start = eventSource.TranslatePoint(new Point(12, eventSource.Bounds.Height / 2), this)!.Value;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var pressed = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var mainVm = DataContext as MainWindowViewModel;
        object? editor = mainVm?.ShowMultiConnectionEditor == true ? mainVm.MultiEditor : mainVm?.Editor;
        eventSource.RaiseEvent(new PointerPressedEventArgs(eventSource, pointer, this, start, 1, pressed, KeyModifiers.None, 1));
        object? currentEditor = mainVm?.ShowMultiConnectionEditor == true ? mainVm.MultiEditor : mainVm?.Editor;
        var preserved = ReferenceEquals(currentEditor, editor);
        if (move)
            Tree.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, Tree, pointer, this,
                destination, 2, pressed, KeyModifiers.None));
        var valid = _jumpHostDropTarget?.Classes.Contains("drop-valid") == true;
        var invalid = _jumpHostDropTarget?.Classes.Contains("drop-invalid") == true;
        Tree.RaiseEvent(new PointerReleasedEventArgs(Tree, pointer, this, move ? destination : start, 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
        return (preserved, valid, invalid);
    }

    internal Point DebugTreeRootDropPoint => Tree.TranslatePoint(new Point(24, Tree.Bounds.Height - 12), this)!.Value;
}
