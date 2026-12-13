using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Views;

public partial class MainWindow
{
    private sealed record SidebarTabRow(TabItem Tab, string Title, string SearchText,
        string? Protocol, string Glyph, int Number, TerminalTabTitleEmphasis Emphasis);

    private readonly Dictionary<TabItem, SidebarTabRow> _sidebarRows = [];
    private readonly BulkObservableCollection<SidebarTabRow> _sidebarResults = [];
    private readonly DispatcherTimer _sidebarTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private string[] _sidebarTerms = [];
    private TabItem? _lastActiveNonEditorTab;
    private bool _showSidebarTabs;
    private bool _syncingSidebar;
    private bool _sidebarRefreshPending;
    private bool _sidebarRevealPending;
    private NotifyCollectionChangedEventArgs? _sidebarChange;
    private TabItem? _sidebarDrag;
    private double _sidebarDragY;

    private void InitializeSidebarTabs()
    {
        SidebarList.ItemTemplate = new FuncDataTemplate<SidebarTabRow>((row, _) => row is null ? null : BuildSidebarRow(row));
        SidebarList.ItemsSource = _sidebarResults;
        SidebarList.SelectionChanged += (_, e) =>
        {
            if (!_syncingSidebar && e.Source == SidebarList && SidebarList.SelectedItem is SidebarTabRow row
                && _sidebarRows.ContainsKey(row.Tab))
                RightTabs.SelectedItem = row.Tab;
        };
        SidebarList.AddHandler(PointerPressedEvent, OnSidebarPressed, RoutingStrategies.Tunnel);
        SidebarList.PointerReleased += OnSidebarReleased;
        SidebarList.PointerCaptureLost += (_, _) => _sidebarDrag = null;
        _sidebarTimer.Tick += (_, _) => ApplySidebarSearch();
        Closed += (_, _) => _sidebarTimer.Stop();
        RightTabs.Items.CollectionChanged += OnSidebarItemsChanged;
        foreach (var tab in RightTabs.Items.OfType<TabItem>())
            TrackSidebarTab(tab);
        UpdateSidebarMode();
        RefreshSidebarResults();
    }

    private void OnSidebarModeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.ShowTabsInSidebar = sender == SidebarTabsButton;
    }

    private void UpdateSidebarMode()
    {
        var show = TreePanel.IsVisible && DataContext is MainWindowViewModel { ShowTabsInSidebar: true };
        SidebarConnectionsButton.Classes.Set("active", !show);
        SidebarTabsButton.Classes.Set("active", show);
        Tree.IsVisible = ConnectionPanelMfaButton.IsVisible = ConnectionPanelActionsButton.IsVisible = !show;
        SidebarTabsPane.IsVisible = show;
        if (_showSidebarTabs == show)
            return;
        _showSidebarTabs = show;
        EditorBody.IsVisible = !show;
        RestoreSidebarWorkspace();
        UpdateTabHeaderVisibility();
        if (show)
        {
            TabOperationsBar.IsVisible = false;
            _tabPages?.Suspend();
            RevealSidebarSelection();
        }
        else
        {
            AttachTabPagesPanel();
            SyncTabPagesBudget();
            ApplyTabSearch();
            EnsureSelectedTabVisible();
            UpdateTabPaginationStatus();
        }
    }

    private void RestoreSidebarWorkspace()
    {
        SidebarWorkspaceEmpty.IsVisible = _showSidebarTabs && _sidebarRows.Count == 0;
        if (!_showSidebarTabs || _sidebarRows.Count == 0 || RightTabs.SelectedItem != EditorTab)
            return;

        RightTabs.SelectedItem = _lastActiveNonEditorTab is { } recent && _sidebarRows.ContainsKey(recent)
            ? recent : RightTabs.Items[1];
    }

    private void ShowEditorTab()
    {
        if (_showSidebarTabs && DataContext is MainWindowViewModel vm)
            vm.ShowTabsInSidebar = false;
        RightTabs.SelectedItem = EditorTab;
    }

    private void UpdateTabHeaderVisibility()
    {
        if (RightTabs.Presenter is { } presenter)
            presenter.IsVisible = !_showSidebarTabs;
    }

    private SidebarTabRow DescribeTab(TabItem tab)
    {
        if (tab.Content is TerminalView { Connection: { } connection })
            return new(tab, GetTerminalTabTitle(connection), TabSearchText(tab), connection.Type.ToString(),
                "", tab.Tag as int? ?? 1, (tab.Header as Control)?.Tag as TerminalTabTitleEmphasis? ?? default);

        var title = tab == GlobalAgentTab ? Localizer.Get("GlobalAiAgent") : TabSearchText(tab).Trim();
        return new(tab, title, title, null, tab == GlobalAgentTab ? "\uE99A" : "\uE70F", 0, default);
    }

    private Control BuildSidebarRow(SidebarTabRow row)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto,22"), ColumnSpacing = 6, Height = 26 };
        Control icon = row.Protocol is null
            ? new TextBlock { Classes = { "icon" }, Text = row.Glyph, VerticalAlignment = VerticalAlignment.Center }
            : new Avalonia.Controls.Shapes.Path { Classes = { "workspace-icon" }, Tag = row.Protocol };
        grid.Children.Add(icon);
        var title = BuildTerminalTabTitle(row.Title, row.Emphasis);
        title.MaxWidth = double.PositiveInfinity;
        title.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        ToolTip.SetTip(grid, row.Title);
        if (BuildTerminalSessionNumber(row.Number) is { } number)
        {
            Grid.SetColumn(number, 2);
            grid.Children.Add(number);
        }
        if (row.Protocol is not null)
        {
            var close = new Button { Classes = { "tab-close" }, Content = "×" };
            ToolTip.SetTip(close, Localizer.Get("Close"));
            close.Click += (_, _) => CloseTerminalTab(row.Tab);
            Grid.SetColumn(close, 3);
            grid.Children.Add(close);
        }
        return grid;
    }

    private void TrackSidebarTab(TabItem tab)
    {
        if (tab == EditorTab)
            return;
        _sidebarRows.Add(tab, DescribeTab(tab));
        tab.PropertyChanged += OnSidebarTabChanged;
    }

    private void OnSidebarTabChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is TabItem tab && (e.Property == TabItem.HeaderProperty || e.Property == TagProperty))
        {
            _sidebarRows[tab] = DescribeTab(tab);
            QueueSidebarRefresh();
        }
    }

    private void RefreshSidebarTitles()
    {
        if (_sidebarRows.ContainsKey(GlobalAgentTab))
            _sidebarRows[GlobalAgentTab] = DescribeTab(GlobalAgentTab);
        QueueSidebarRefresh();
    }

    private void OnSidebarItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _sidebarDrag = null;
            foreach (var tab in _sidebarRows.Keys)
                tab.PropertyChanged -= OnSidebarTabChanged;
            _sidebarRows.Clear();
            foreach (var tab in RightTabs.Items.OfType<TabItem>())
                TrackSidebarTab(tab);
        }
        else
        {
            if (e.OldItems is not null)
                foreach (TabItem tab in e.OldItems)
                {
                    tab.PropertyChanged -= OnSidebarTabChanged;
                    _sidebarRows.Remove(tab);
                    if (_sidebarDrag == tab)
                        _sidebarDrag = null;
                }
            if (e.NewItems is not null)
                foreach (TabItem tab in e.NewItems)
                    TrackSidebarTab(tab);
        }
        QueueSidebarRefresh(e);
    }

    // One dispatcher turn may open or close hundreds of tabs. Publish only the final projection.
    private void QueueSidebarRefresh(NotifyCollectionChangedEventArgs? change = null)
    {
        if (_sidebarRefreshPending)
        {
            _sidebarChange = null;
            return;
        }
        _sidebarChange = change;
        _sidebarRefreshPending = true;
        Dispatcher.UIThread.Post(RefreshSidebarResults, DispatcherPriority.Normal);
    }

    private void RefreshSidebarResults()
    {
        // Resolve automatic fallback only after a close or reorder has finished.
        if (_lastActiveNonEditorTab is { } recent && !_sidebarRows.ContainsKey(recent))
            _lastActiveNonEditorTab = null;
        RestoreSidebarWorkspace();
        var change = _sidebarChange;
        _sidebarChange = null;
        _sidebarRefreshPending = false;
        if (_sidebarRevealPending && _showSidebarTabs && RightTabs.SelectedItem is TabItem selected
            && _sidebarRows.TryGetValue(selected, out var target) && !MatchesTabSearch(target.SearchText, _sidebarTerms))
        {
            SidebarSearch.Text = "";
            _sidebarTerms = [];
            change = null;
        }
        _syncingSidebar = true;
        try
        {
            if (change is { Action: NotifyCollectionChangedAction.Add, NewItems.Count: 1 }
                && change.NewItems[0] is TabItem added && added != EditorTab)
            {
                var row = _sidebarRows[added];
                if (MatchesTabSearch(row.SearchText, _sidebarTerms))
                {
                    var position = SidebarIndex(change.NewStartingIndex);
                    var index = _sidebarTerms.Length == 0 ? position
                        : SidebarTabs().Take(position)
                            .Count(t => MatchesTabSearch(_sidebarRows[t].SearchText, _sidebarTerms));
                    _sidebarResults.Insert(index, row);
                }
            }
            else if (change is { Action: NotifyCollectionChangedAction.Remove, OldItems.Count: 1 }
                && change.OldItems[0] is TabItem removed)
            {
                var row = _sidebarResults.FirstOrDefault(r => r.Tab == removed);
                if (row is not null)
                    _sidebarResults.Remove(row);
            }
            else
                _sidebarResults.ReplaceAll(SidebarTabs().Select(t => _sidebarRows[t])
                    .Where(row => MatchesTabSearch(row.SearchText, _sidebarTerms)));

            SidebarTabCount.Text = _sidebarRows.Count.ToString();
            SidebarResultCount.Text = $"{_sidebarResults.Count} / {_sidebarRows.Count}";
            SidebarEmpty.Text = Localizer.Get(_sidebarRows.Count == 0 ? "SidebarTabsEmpty" : "SidebarTabsNoMatches");
            SidebarEmpty.IsVisible = _sidebarResults.Count == 0;
            SidebarClear.IsVisible = !string.IsNullOrEmpty(SidebarSearch.Text);
            SyncSidebarSelection(_sidebarRevealPending);
            _sidebarRevealPending = false;
        }
        finally { _syncingSidebar = false; }
    }

    // EditorTab is permanently pinned at index zero in RightTabs.
    internal static int SidebarIndex(int tabIndex) => tabIndex - 1;

    private IEnumerable<TabItem> SidebarTabs() => RightTabs.Items.Skip(1).Cast<TabItem>();

    private void SyncSidebarSelection(bool reveal)
    {
        var selected = RightTabs.SelectedItem as TabItem;
        var row = selected is null ? null : _sidebarRows.GetValueOrDefault(selected);
        SidebarList.SelectedItem = row is not null && MatchesTabSearch(row.SearchText, _sidebarTerms) ? row : null;
        if (reveal && _showSidebarTabs && SidebarList.SelectedItem is not null)
            SidebarList.ScrollIntoView(SidebarList.SelectedItem);
    }

    private void RevealSidebarSelection()
    {
        if (RightTabs.SelectedItem is not TabItem tab)
            return;
        if (tab == EditorTab)
        {
            QueueSidebarRefresh();
            return;
        }
        if (_sidebarRefreshPending || !_sidebarRows.TryGetValue(tab, out var row))
        {
            _sidebarRevealPending = true;
            return;
        }
        if (!MatchesTabSearch(row.SearchText, _sidebarTerms))
        {
            ClearSidebarSearch();
            return;
        }
        _syncingSidebar = true;
        try { SyncSidebarSelection(true); }
        finally { _syncingSidebar = false; }
    }

    private void OnSidebarSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _sidebarTimer.Stop();
        if (_sidebarTerms.Length != 0 || !string.IsNullOrEmpty(SidebarSearch.Text))
            _sidebarTimer.Start();
        else
            SidebarClear.IsVisible = false;
    }

    private void ApplySidebarSearch()
    {
        _sidebarTimer.Stop();
        var terms = TabSearchTerms(SidebarSearch.Text);
        SidebarClear.IsVisible = !string.IsNullOrEmpty(SidebarSearch.Text);
        if (_sidebarTerms.SequenceEqual(terms))
            return;
        _sidebarTerms = terms;
        _sidebarRevealPending |= terms.Length == 0;
        QueueSidebarRefresh();
    }

    private void ClearSidebarSearch()
    {
        SidebarSearch.Text = "";
        _sidebarRevealPending = true;
        ApplySidebarSearch();
        if (!_sidebarRefreshPending)
            QueueSidebarRefresh();
    }

    private void OnSidebarClear(object? sender, RoutedEventArgs e) => ClearSidebarSearch();

    private void OnSidebarSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            ClearSidebarSearch();
        else if (e.Key == Key.Enter)
        {
            ApplySidebarSearch();
            var tab = SidebarTabs().FirstOrDefault(t =>
                MatchesTabSearch(_sidebarRows[t].SearchText, _sidebarTerms));
            if (tab is not null)
            {
                RightTabs.SelectedItem = tab;
                RevealSidebarSelection();
                (tab.Content as TerminalView)?.RestoreLastFocus();
            }
        }
        else
            return;
        e.Handled = true;
    }

    internal Control ScriptChooserAnchor(TabItem tab) =>
        !_showSidebarTabs ? tab :
        _sidebarRows.TryGetValue(tab, out var row) && SidebarList.ContainerFromItem(row) is Control container
            ? container : SidebarList;

    private bool CanDragSidebarTabs()
    {
        if (!_showSidebarTabs || !string.IsNullOrEmpty(SidebarSearch.Text) || _sidebarTerms.Length != 0
            || _sidebarTimer.IsEnabled || _sidebarRefreshPending || _syncingSidebar
            || _sidebarResults.Count == 0 || _sidebarResults.Count != _sidebarRows.Count)
            return false;
        return _sidebarResults.Select(row => row.Tab).SequenceEqual(SidebarTabs());
    }

    private void OnSidebarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source
            || source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: SidebarTabRow row } item)
            return;
        var point = e.GetCurrentPoint(SidebarList);
        if (row.Tab.Content is not TerminalView { Connection: { } connection })
        {
            e.Handled = point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
            return;
        }
        if (point.Properties.IsRightButtonPressed)
        {
            var menu = BuildTerminalTabContextMenu(connection, row.Tab);
            item.ContextMenu = menu;
            menu.Closed += (_, _) => item.ContextMenu = null;
            menu.Open(item);
        }
        else if (source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        else if (point.Properties.IsMiddleButtonPressed || (point.Properties.IsLeftButtonPressed && e.ClickCount == 2))
            CloseTerminalTab(row.Tab);
        else if (point.Properties.IsLeftButtonPressed)
        {
            if (RightTabs.SelectedItem == row.Tab)
                ((TerminalView)row.Tab.Content).RestoreLastFocus();
            else
                RightTabs.SelectedItem = row.Tab;
            if (CanDragSidebarTabs())
            {
                _sidebarDrag = row.Tab;
                _sidebarDragY = point.Position.Y;
                e.Pointer.Capture(SidebarList);
            }
        }
        else
            return;
        e.Handled = true;
    }

    private void OnSidebarReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_sidebarDrag is not { } tab)
            return;
        _sidebarDrag = null;
        e.Pointer.Capture(null);
        var y = e.GetPosition(SidebarList).Y;
        if (Math.Abs(y - _sidebarDragY) >= TerminalTabDragThreshold)
            DropSidebarTab(tab, y);
        e.Handled = true;
    }

    private void DropSidebarTab(TabItem tab, double y)
    {
        if (tab.Content is not TerminalView || !CanDragSidebarTabs())
            return;
        foreach (var item in SidebarList.GetRealizedContainers().OrderBy(c => c.Bounds.Y))
        {
            if (item.TranslatePoint(default, SidebarList) is not { } origin || y < origin.Y || y > origin.Y + item.Bounds.Height)
                continue;
            if (item.DataContext is SidebarTabRow target)
            {
                var index = RightTabs.Items.IndexOf(target.Tab);
                if (index >= 0)
                    MoveTabToInsertionIndex(tab, index + (y > origin.Y + item.Bounds.Height / 2 ? 1 : 0));
            }
            return;
        }
    }
}
