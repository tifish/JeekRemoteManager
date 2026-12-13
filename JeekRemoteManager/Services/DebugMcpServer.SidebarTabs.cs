using System.Collections.Specialized;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Controls;
using JeekRemoteManager.ViewModels;
using JeekRemoteManager.Views;
using JeekTools;

namespace JeekRemoteManager.Services;

internal static partial class DebugMcpServer
{
    private static async Task<JsonObject> SidebarTabsCheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("jrm-sidebar-").FullName;
        var machine = Path.Combine(root, "machine.json");
        var roaming = Path.Combine(root, "roaming.json");
        var report = new StringBuilder();
        var passed = true;
        void Check(string name, bool ok) { passed &= ok; report.AppendLine($"{name}={ok}"); }
        MainWindow window = null!;
        MainWindowViewModel vm = null!;
        TabControl tabs = null!;
        ListBox list = null!;
        TextBox search = null!;
        PagedTabPanel pages = null!;
        TabItem[] real = [];
        var changes = 0;
        var measures = 0;
        double offset = 0;
        double treeOffset = 0;
        ListBox tree = null!;
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void KeyPress(Key key) => search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        async Task Step(Action action, int delay = 60)
        {
            await OnUiAsync(() => { action(); return true; });
            await Task.Delay(delay);
        }
        void CheckEmptyWorkspace(string name)
        {
            Check(name, vm.ShowTabsInSidebar && list.ItemCount == 0 && tabs.Items.Count == 1
                && tabs.SelectedItem == window.DebugEditorTab && !Find<Border>("EditorBody").IsVisible
                && Find<TextBlock>("SidebarTabCount").Text == "0" && Find<TextBlock>("SidebarEmpty").IsVisible
                && Find<TextBlock>("SidebarEmpty").Text == Localizer.Get("SidebarTabsEmpty")
                && Find<TextBlock>("SidebarWorkspaceEmpty").IsEffectivelyVisible);
        }
        void CheckViewport(int index)
        {
            window.UpdateLayout();
            var count = list.GetVisualDescendants().OfType<ListBoxItem>().Count();
            report.AppendLine($"containers[{index}]={count}");
            Check($"viewport{index}", list.ItemsPanelRoot is VirtualizingStackPanel && count is > 0 and < 80
                && list.ContainerFromIndex(index) is not null);
        }
        void CheckSession(int index, string? suffix)
        {
            var header = (Grid)((Border)real[index].Header!).Child!;
            var row = list.ContainerFromIndex(index + 1)!.GetVisualDescendants().OfType<Grid>()
                .Single(g => g.Children.OfType<Button>().Any(b => b.Classes.Contains("tab-close")));
            static string? Number(Grid grid) => grid.Children.OfType<TextBlock>().SingleOrDefault()?.Text;
            var title = ToolTip.GetTip(header.Children[1]);
            Check($"session{index}", Number(header) == suffix && Number(row) == suffix
                && title is string && Equals(title, ToolTip.GetTip(row.Children[1])) && Equals(title, ToolTip.GetTip(row)));
        }
        void Press(int index, int? drop = null, bool middle = false)
        {
            var item = list.ContainerFromIndex(index)!;
            var start = item.TranslatePoint(new Point(12, 12), window)!.Value;
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var props = middle
                ? new PointerPointProperties(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed)
                : new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            item.RaiseEvent(new PointerPressedEventArgs(item, pointer, window, start, 1, props, KeyModifiers.None, 1));
            if (middle)
                return;
            var end = drop is int target ? list.ContainerFromIndex(target)!.TranslatePoint(new Point(12, 3), window)!.Value : start;
            list.RaiseEvent(new PointerReleasedEventArgs(list, pointer, window, end, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
        }
        try
        {
            await Step(() =>
            {
                var settings = new SettingsService(machine, roaming);
                settings.Settings.StorageLocation = StorageLocation.CustomDirectory;
                settings.Settings.CustomStoragePath = root;
                var store = new ConnectionStore(settings.ResolveConnectionsRoot());
                var folder = store.CreateFolder(store.RootPath, "connections");
                for (var i = 0; i < 45; i++)
                    store.Save(new Models.Connection { Name = $"sidebar-{i}", Host = "localhost" }, folder);
                vm = new MainWindowViewModel(store, new ConnectionLauncher(), settings);
                window = new MainWindow { DataContext = vm, Width = 1000, Height = 640, ShowActivated = false, ShowInTaskbar = false };
                tabs = Find<TabControl>("RightTabs");
                list = Find<ListBox>("SidebarList");
                search = Find<TextBox>("SidebarSearch");
                window.Show();
                window.UpdateLayout();
                pages = (PagedTabPanel)tabs.ItemsPanelRoot!;
                tabs.Items.Add(Find<TabItem>("GlobalAgentTab"));
                // The last tab shares the first tab's source path and takes session number 2.
                real = Enumerable.Range(0, 5).Append(0).Select(window.DebugCreatePaginationTab).ToArray();
                tabs.SelectedItem = real[4];
            }, 150);
            await Step(() =>
            {
                Check("defaultTop", tabs.Presenter!.IsVisible && Find<Grid>("TabOperationsBar").IsVisible);
                tree = Find<ListBox>("Tree");
                tree.SelectedIndex = 40;
                tree.SelectedItems!.Add(tree.Items[41]);
                tree.ScrollIntoView(41);
            });
            await Step(() =>
            {
                treeOffset = tree.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y;
                tabs.SelectedItem = real[4];
                tabs.SelectedItem = window.DebugEditorTab;
                Click("SidebarTabsButton");
            });
            await Step(() =>
            {
                var content = tabs.GetVisualDescendants().OfType<ContentPresenter>().First(c => c.Name == "PART_SelectedContentHost");
                var y = content.TranslatePoint(default, tabs)?.Y;
                report.AppendLine($"contentTop={y}");
                Check("recentSession", tabs.SelectedItem == real[4] && list.SelectedIndex == 5
                    && list.ItemCount == 7 && Find<TextBlock>("SidebarTabCount").Text == "7"
                    && !Find<Border>("EditorBody").IsVisible && !Find<TextBlock>("SidebarWorkspaceEmpty").IsVisible);
                Check("sidebar", list.IsEffectivelyVisible && !Find<ListBox>("Tree").IsVisible
                    && !tabs.Presenter!.IsVisible && !Find<Grid>("TabOperationsBar").IsVisible && y is >= 0 and < 1);
                Click("ToggleTreePanelButton");
            });
            await Step(() =>
            {
                Check("collapsed", tabs.Presenter!.IsVisible && pages.IsOnCurrentPage(real[4])
                    && Find<Grid>("TabOperationsBar").IsVisible && new SettingsService(machine, roaming).Settings.ShowTabsInSidebar);
                tabs.SelectedItem = window.DebugEditorTab;
                Click("ToggleTreePanelButton");
            });
            await Step(() =>
            {
                Check("expanded", tabs.SelectedItem == real[4] && list.SelectedIndex == 5 && !tabs.Presenter!.IsVisible && list.IsEffectivelyVisible);
                CheckSession(0, null);
                CheckSession(5, "(2)");
                search.Text = "PROD host-2 folder/server-002";
            }, 200);
            await Step(() =>
            {
                Check("multiTerm", list.ItemCount == 1 && tabs.SelectedItem == real[4] && list.SelectedItem is null);
                KeyPress(Key.Enter);
                Check("enter", tabs.SelectedItem == real[2]);
                search.Text = "no-match-zzz";
            }, 200);
            await Step(() =>
            {
                Check("empty", list.ItemCount == 0 && Find<TextBlock>("SidebarEmpty").IsVisible
                    && Find<TextBlock>("SidebarResultCount").Text == "0 / 7"
                    && Find<TextBlock>("SidebarEmpty").Text == Localizer.Get("SidebarTabsNoMatches") && tabs.SelectedItem == real[2]);
                KeyPress(Key.Escape);
            });
            await Step(() =>
            {
                Check("escape", list.ItemCount == 7 && list.SelectedIndex == 3 && string.IsNullOrEmpty(search.Text));
                search.Text = "prod";
            }, 200);
            await Step(() =>
            {
                Press(5, 0);
                Check("filteredDragDisabled", tabs.Items[7] == real[5]);
                search.Text = "";
                Press(5, 0);
                Check("debouncedClearDragDisabled", list.ItemCount == 6 && tabs.Items[7] == real[5]);
                search.Text = "host-1";
            }, 200);
            await Step(() => tabs.SelectedItem = real[3]);
            await Step(() =>
            {
                Check("external", string.IsNullOrEmpty(search.Text) && list.SelectedIndex == 4);
                Press(3);
                Check("activate", tabs.SelectedItem == real[2] && window.ScriptChooserAnchor(real[2]) == list.ContainerFromIndex(3));
                var background = list.ContainerFromIndex(6)!;
                using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                background.RaiseEvent(new PointerPressedEventArgs(background, pointer, window,
                    background.TranslatePoint(new Point(10, 10), window)!.Value, 1,
                    new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                    KeyModifiers.None, 1));
                Check("contextTarget", tabs.SelectedItem == real[2] && background.ContextMenu is { IsOpen: true }
                    && window.ScriptChooserAnchor(real[5]) == background);
                background.ContextMenu?.Close();
                Press(6, 0);
            });
            await Step(() =>
            {
                Check("drag", tabs.Items[0] == window.DebugEditorTab && tabs.Items[1] == Find<TabItem>("GlobalAgentTab")
                    && tabs.Items[2] == real[5] && tabs.SelectedItem == real[5] && list.SelectedIndex == 1);
                Press(3, middle: true);
                Check("backgroundClose", !tabs.Items.Contains(real[1]) && tabs.SelectedItem == real[5]);
            });
            await Step(() =>
            {
                Press(3);
                Press(3, middle: true);
                Check("activeClose", !tabs.Items.Contains(real[2]) && tabs.SelectedItem == real[0]);
            });
            await Step(() =>
            {
                ((INotifyCollectionChanged)list.ItemsSource!).CollectionChanged += (_, _) => changes++;
                window.CloseOtherTerminalTabs(real[0]);
            });
            await Step(() =>
            {
                Check("batchClose", changes == 1 && list.ItemCount == 2 && tabs.Items.Contains(window.DebugEditorTab)
                    && tabs.Items.Contains(Find<TabItem>("GlobalAgentTab")) && tabs.SelectedItem == real[0]);
                changes = 0;
                measures = pages.MeasureCount;
                for (var i = 0; i < 1000; i++)
                    tabs.Items.Add(new TabItem { Header = $"lightweight {i}" });
            }, 150);
            await Step(() =>
            {
                Check("batchAdd", changes == 1 && list.ItemCount == 1002);
                CheckViewport(0);
                list.ScrollIntoView(500);
            });
            await Step(() =>
            {
                CheckViewport(500);
                offset = list.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y;
                tabs.Items.Add(new TabItem { Header = "extra" });
            });
            await Step(() =>
            {
                Check("stableScroll", offset > 0 && Math.Abs(list.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y - offset) < 1);
                list.ScrollIntoView(list.ItemCount - 1);
            });
            await Step(() =>
            {
                CheckViewport(list.ItemCount - 1);
                Check("noHeaderMeasure", measures == pages.MeasureCount);
                while (tabs.Items.Count > 3)
                    tabs.Items.RemoveAt(tabs.Items.Count - 1);
                Click("SidebarConnectionsButton");
            });
            await Step(() => Check("connections", tabs.Presenter!.IsVisible && Find<ListBox>("Tree").IsVisible
                && !list.IsEffectivelyVisible && !new SettingsService(machine, roaming).Settings.ShowTabsInSidebar));
            await Step(() =>
            {
                Check("treePreserved", tree == Find<ListBox>("Tree") && tree.ItemCount == 46
                    && tree.SelectedItems?.Count == 2 && treeOffset > 0
                    && Math.Abs(tree.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y - treeOffset) < 1);
                vm.ShowTabsInSidebar = true;
                vm.StopWatchingForDebug();
                window.Close();
                window.DataContext = null;
                var settings = new SettingsService(machine, roaming);
                vm = new MainWindowViewModel(new ConnectionStore(settings.ResolveConnectionsRoot()), new ConnectionLauncher(), settings);
                window = new MainWindow { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
            });
            await Step(() =>
            {
                tabs = Find<TabControl>("RightTabs");
                list = Find<ListBox>("SidebarList");
                Check("startup", list.IsEffectivelyVisible && !tabs.Presenter!.IsVisible);
                CheckEmptyWorkspace("startupEmpty");
                Click("ToggleTreePanelButton");
            });
            await Step(() =>
            {
                Check("collapsedEditor", Find<Border>("EditorBody").IsEffectivelyVisible && tabs.Presenter!.IsVisible);
                Click("ToggleTreePanelButton");
            });
            await Step(() =>
            {
                CheckEmptyWorkspace("expandedEmpty");
                real = [window.DebugCreatePaginationTab(1), window.DebugCreatePaginationTab(2)];
            });
            await Step(() =>
            {
                Check("firstAvailable", tabs.SelectedItem == real[0] && list.SelectedIndex == 0);
                Press(1, 0);
            });
            await Step(() =>
            {
                Check("firstDrop", tabs.Items[0] == window.DebugEditorTab && tabs.Items[1] == real[1]
                    && tabs.Items[2] == real[0] && list.SelectedIndex == 0);
                Press(0, middle: true);
            });
            await Step(() =>
            {
                Check("closeFirst", tabs.SelectedItem == real[0] && list.SelectedIndex == 0);
                Press(0, middle: true);
            });
            await Step(() =>
            {
                CheckEmptyWorkspace("lastClosed");
                vm.NewSshCommand.Execute(null);
            });
            await Step(() =>
            {
                Check("explicitEdit", !vm.ShowTabsInSidebar && Find<Border>("EditorBody").IsEffectivelyVisible);
                Click("SidebarTabsButton");
                CheckEmptyWorkspace("switchEmpty");
                Click("SidebarConnectionsButton");
            });
            await Step(() => Check("restoreHeaders", Find<Border>("EditorBody").IsEffectivelyVisible && tabs.Presenter!.IsVisible
                && tabs.ItemsPanelRoot is PagedTabPanel { MatchingCount: 1 }));
            return ToolText($"{(passed ? "PASS" : "FAIL")}: sidebar tabs\n{report}", isError: !passed);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                vm?.StopWatchingForDebug();
                window?.Close();
                if (window is not null)
                    window.DataContext = null;
                return true;
            });
            Directory.Delete(root, recursive: true);
        }
    }
}
