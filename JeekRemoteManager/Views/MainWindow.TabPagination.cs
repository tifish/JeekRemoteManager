using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekRemoteManager.Controls;
using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Views;

public partial class MainWindow
{
    private PagedTabPanel? _tabPages;
    private string[] _tabSearchTerms = [];

    private void InitializeTabPagination()
    {
        RightTabs.TemplateApplied += (_, _) =>
        {
            UpdateTabHeaderVisibility();
            Dispatcher.UIThread.Post(AttachTabPagesPanel, DispatcherPriority.Loaded);
        };
        RightTabs.SizeChanged += (_, _) =>
        {
            AttachTabPagesPanel();
            SyncTabPagesBudget();
        };
    }

    private void AttachTabPagesPanel()
    {
        if (_tabPages is null && RightTabs.ItemsPanelRoot is PagedTabPanel panel)
        {
            _tabPages = panel;
            panel.PaginationChanged += (_, _) => UpdateTabPaginationStatus();
            if (_showSidebarTabs)
                return;
            SyncTabPagesBudget();
            ApplyTabSearch();
            EnsureSelectedTabVisible();
        }
    }

    private void SyncTabPagesBudget()
    {
        if (_showSidebarTabs || _tabPages is not { } pages)
            return;
        pages.MaxRows = (int)(TabMaxRowsBox.Value ?? 5);
        pages.HeightBudget = Math.Max(34, RightTabs.Bounds.Height - 120);
    }

    internal TabItem DebugCreatePaginationTab(int index)
    {
        var connection = new Models.Connection { Name = $"pagination-server-prod-{index:000}", Host = $"host-{index}", Type = Models.ConnectionType.Ssh };
        var (view, tab) = CreateTerminalTab(connection, $"pagination/folder/server-{index:000}", select: false);
        view.DebugAttachConnectionWithoutConnecting(connection, $"pagination/folder/server-{index:000}");
        return tab;
    }

    private string TabSearchText(Control control)
    {
        if (control is TabItem { Content: TerminalView view } tab && view.Connection is { } connection)
            return $"{GetTerminalTabTitle(connection)} {connection.Name} {connection.Host} {view.SourcePath} {(tab.Tag is int n ? n : 1)}";
        if (ReferenceEquals(control, EditorTab) && DataContext is MainWindowViewModel vm)
            return vm.EditorTabTitle;
        return control is TabItem item
            ? $"{item.Header as string} {string.Join(" ", (item.Header as Control)?.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text) ?? [])}"
            : "";
    }

    private bool MatchesTabSearch(Control control)
    {
        return _tabSearchTerms.Length == 0 || MatchesTabSearch(TabSearchText(control), _tabSearchTerms);
    }

    private static string[] TabSearchTerms(string? text) =>
        (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool MatchesTabSearch(string searchText, string[] terms)
    {
        foreach (var term in terms)
        {
            if (!searchText.Contains(term, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private void ApplyTabSearch()
    {
        if (_showSidebarTabs)
            return;
        _tabSearchTerms = TabSearchTerms(TabSearchBox?.Text);
        _tabPages?.SetFilter(MatchesTabSearch);
    }

    private void EnsureSelectedTabVisible()
    {
        if (_showSidebarTabs)
        {
            RevealSidebarSelection();
            return;
        }
        if (_tabPages is null || RightTabs?.SelectedItem is not Control selected)
            return;
        if (!MatchesTabSearch(selected))
        {
            TabSearchBox.Text = "";
            ApplyTabSearch();
        }
        _tabPages.EnsureVisible(selected);
    }

    private void UpdateTabPaginationStatus()
    {
        if (_showSidebarTabs || _tabPages is not { } pages)
            return;
        // Count every page: a one-row page still needs navigation when other pages exist.
        // Keep an active search accessible even when its results fit on one row.
        TabOperationsBar.IsVisible = pages.TotalRows > 1 || !string.IsNullOrEmpty(TabSearchBox.Text);
        TabPageText.Text = $"{pages.CurrentPage + 1} / {pages.PageCount}";
        PreviousTabPageButton.IsEnabled = pages.CurrentPage > 0;
        NextTabPageButton.IsEnabled = pages.CurrentPage < pages.PageCount - 1;
        TabSearchCount.Text = string.IsNullOrWhiteSpace(TabSearchBox.Text) ? "" : $"{pages.MatchingCount}";
        ClearTabSearchButton.IsEnabled = !string.IsNullOrEmpty(TabSearchBox.Text);
    }

    private void OnTabSearchChanged(object? sender, TextChangedEventArgs e) => ApplyTabSearch();
    private void OnClearTabSearch(object? sender, RoutedEventArgs e)
    {
        TabSearchBox.Text = "";
        EnsureSelectedTabVisible();
    }
    private void OnPreviousTabPage(object? sender, RoutedEventArgs e) => _tabPages?.MovePage(-1);
    private void OnNextTabPage(object? sender, RoutedEventArgs e) => _tabPages?.MovePage(1);
    private void OnTabMaxRowsChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_tabPages is not null && e.NewValue is { } rows)
        {
            var wholeRows = Math.Clamp(decimal.Truncate(rows), 1, 20);
            if (wholeRows != rows)
                TabMaxRowsBox.Value = wholeRows;
            _tabPages.MaxRows = (int)wholeRows;
            EnsureSelectedTabVisible();
        }
    }
    private void OnTabSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TabSearchBox.Text = "";
            EnsureSelectedTabVisible();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _tabPages is { } pages)
        {
            var match = RightTabs.Items.OfType<TabItem>().FirstOrDefault(pages.IsOnCurrentPage);
            if (match is not null)
            {
                RightTabs.SelectedItem = match;
                EnsureSelectedTabVisible();
                if (match.Content is TerminalView view)
                    view.RestoreLastFocus();
            }
            e.Handled = true;
        }
    }
}
