using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekRemoteManager.Models;
using JeekRemoteManager.ViewModels;
using JeekRemoteManager.Views;
using JeekTools;

namespace JeekRemoteManager.Services;

internal static partial class DebugMcpServer
{
    private static async Task<JsonObject> ConnectionTreeVirtualizationCheckAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "jrm-tree-virt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var master = MasterKeyService.Current;
        var checks = new Dictionary<string, bool>();
        var diagnostics = new List<string>();
        void Check(string name, bool passed) => checks[name] = passed;

        var state = await OnUiAsync(() =>
        {
            var settings = new SettingsService(Path.Combine(root, "machine.json"), Path.Combine(root, "roaming.json"));
            settings.Settings.StorageLocation = StorageLocation.CustomDirectory;
            settings.Settings.CustomStoragePath = root;
            var store = new ConnectionStore(settings.ResolveConnectionsRoot());

            // Create 5 folders x 50 SSH connections = 250 connections; first 10 carry fresh
            // uncached jrm1 password blobs (Encrypt never adds new salts to the decryption cache).
            for (var g = 0; g < 5; g++)
            {
                var folder = store.CreateFolder(store.RootPath, $"group-{g:00}");
                for (var i = 0; i < 50; i++)
                {
                    var index = g * 50 + i;
                    var encrypted = index < 10 && master is { IsUnlocked: true }
                        ? PasswordProtector.Encrypt($"probe-secret-{index}")
                        : "";
                    store.Save(new Connection
                    {
                        Name = $"srv-{index:000}",
                        Type = ConnectionType.Ssh,
                        Host = $"10.0.{g}.{i + 1}",
                        Port = 22,
                        Username = "ops",
                        EncryptedPassword = encrypted,
                    }, folder);
                }
            }

            var derivationsBeforeLoad = master?.BlobKeyDerivationsForDebug ?? 0;
            var vm = new MainWindowViewModel(store, new ConnectionLauncher(), settings);
            var derivationsAfterLoad = master?.BlobKeyDerivationsForDebug ?? 0;

            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1040,
                Height = 620,
                ShowActivated = false,
                ShowInTaskbar = false,
                Title = "Connection tree virtualization probe",
            };
            window.Show();
            window.UpdateLayout();
            return (Vm: vm, Window: window, Store: store, DerivationsOnLoad: derivationsAfterLoad - derivationsBeforeLoad);
        });

        try
        {
            await Task.Delay(150);

            await OnUiAsync(() =>
            {
                var vm = state.Vm;
                var window = state.Window;
                var tree = window.FindControl<ListBox>("Tree")!;

                Check("zeroDerivationsOnTreeLoad", state.DerivationsOnLoad == 0);
                diagnostics.Add($"derivationsOnLoad={state.DerivationsOnLoad}");

                var isVirtualizing = tree.ItemsPanelRoot is VirtualizingStackPanel;
                var realizedCount = tree.GetVisualDescendants().OfType<ListBoxItem>().Count();
                Check("virtualizingPanelActive", isVirtualizing);
                Check("realizedContainersBounded", vm.VisibleNodes.Count == 255 && realizedCount > 0 && realizedCount < 80);
                diagnostics.Add($"visibleNodes={vm.VisibleNodes.Count}, realizedContainers={realizedCount}, panel={tree.ItemsPanelRoot?.GetType().Name}");

                // Lazy bastion resolution: accessing ResolvedBastionProfile on one encrypted SSH
                // connection derives only that connection's key on demand.
                var firstFolder = vm.Nodes.First(n => n.IsFolder && !n.IsRecent);
                var encryptedConn = firstFolder.Children.First(c => !string.IsNullOrEmpty(c.Connection?.EncryptedPassword)).Connection!;
                var beforeLazy = master?.BlobKeyDerivationsForDebug ?? 0;
                var profile = encryptedConn.ResolvedBastionProfile;
                var afterLazy = master?.BlobKeyDerivationsForDebug ?? 0;
                Check("lazyBastionResolution", profile is not null && (master is not { IsUnlocked: true } || afterLazy - beforeLazy == 1));
                diagnostics.Add($"derivationsOnLazyResolve={afterLazy - beforeLazy}");

                // Incremental collapse/expand emits a single range notification, preserves
                // unrelated selection in another folder below, and does not yank scroll offset
                // down to the shifted selection (the BandwagonHost -> ACEBGP regression).
                var secondFolder = vm.Nodes.Where(n => n.IsFolder && !n.IsRecent).ElementAt(1);
                var unrelatedTarget = secondFolder.Children[0];
                vm.SelectedNode = unrelatedTarget;
                var countBeforeCollapse = vm.VisibleNodes.Count;
                var collapseEvents = 0;
                var expandEvents = 0;
                NotifyCollectionChangedEventHandler countCollapse = (_, _) => collapseEvents++;
                NotifyCollectionChangedEventHandler countExpand = (_, _) => expandEvents++;

                vm.VisibleNodes.CollectionChanged += countCollapse;
                firstFolder.IsExpanded = false;
                vm.VisibleNodes.CollectionChanged -= countCollapse;
                var countAfterCollapse = vm.VisibleNodes.Count;
                var selectionPreserved = ReferenceEquals(vm.SelectedNode, unrelatedTarget);

                // Reset scroll to the top with secondFolder selected below firstFolder,
                // then expand firstFolder (50 items) and verify viewport stays at top.
                if (tree.Scroll is not null)
                    tree.Scroll.Offset = default;
                tree.UpdateLayout();
                var scrollBeforeExpand = tree.Scroll?.Offset ?? default;

                vm.VisibleNodes.CollectionChanged += countExpand;
                firstFolder.IsExpanded = true;
                vm.VisibleNodes.CollectionChanged -= countExpand;
                var countAfterExpand = vm.VisibleNodes.Count;
                Check("incrementalCollapseExpandPreservesSelection",
                    countAfterCollapse == countBeforeCollapse - 50
                    && countAfterExpand == countBeforeCollapse
                    && selectionPreserved);
                Check("singleNotificationOnExpandCollapse",
                    collapseEvents == 1 && expandEvents == 1);
                diagnostics.Add(
                    $"collapseCounts={countBeforeCollapse}->{countAfterCollapse}->{countAfterExpand}, "
                    + $"selectionPreserved={selectionPreserved}, collapseEvents={collapseEvents}, "
                    + $"expandEvents={expandEvents}, scrollBeforeExpand={scrollBeforeExpand}");

                return true;
            });

            // Flush any queued dispatcher work (where SelectingItemsControl's AutoScrollToSelectedItem
            // used to post N ScrollIntoView callbacks) and verify the viewport did not jump.
            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);

            await OnUiAsync(() =>
            {
                var vm = state.Vm;
                var window = state.Window;
                var tree = window.FindControl<ListBox>("Tree")!;
                var firstFolder = vm.Nodes.First(n => n.IsFolder && !n.IsRecent);
                var scrollAfterExpand = tree.Scroll?.Offset ?? default;
                Check("expandAboveSelectionKeepsScrollOffset", scrollAfterExpand.Y < 1.0);
                diagnostics.Add($"scrollAfterExpand={scrollAfterExpand}, autoScroll={tree.AutoScrollToSelectedItem}");

                // Left/Right keyboard navigation: child -> Left jumps to parent; parent -> Left collapses;
                // collapsed parent -> Right expands; expanded parent -> Right enters first child.
                var childNode = firstFolder.Children[0];
                vm.SelectedNode = childNode;
                tree.ScrollIntoView(childNode);
                tree.UpdateLayout();
                (tree.ContainerFromItem(childNode) as ListBoxItem)?.Focus();
                window.DebugRaiseFocusedTreeKey(Key.Left);
                var leftToParent = ReferenceEquals(vm.SelectedNode, firstFolder);
                (tree.ContainerFromItem(firstFolder) as ListBoxItem)?.Focus();
                window.DebugRaiseFocusedTreeKey(Key.Left);
                var leftCollapses = !firstFolder.IsExpanded;
                window.DebugRaiseFocusedTreeKey(Key.Right);
                var rightExpands = firstFolder.IsExpanded;
                window.DebugRaiseFocusedTreeKey(Key.Right);
                var rightToFirstChild = ReferenceEquals(vm.SelectedNode, firstFolder.Children[0]);
                Check("leftRightKeyboardNavigation", leftToParent && leftCollapses && rightExpands && rightToFirstChild);
                diagnostics.Add($"keys=leftToParent:{leftToParent},leftCollapses:{leftCollapses},rightExpands:{rightExpands},rightToChild:{rightToFirstChild}");

                // Off-screen selection near the bottom scrolls into view and realizes/focuses container.
                var bottomNode = vm.Nodes.Last(n => n.IsFolder && !n.IsRecent).Children.Last();
                vm.SelectedNode = bottomNode;
                vm.RequestFocusTreeNode?.Invoke(bottomNode);
                return true;
            });

            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);

            await OnUiAsync(() =>
            {
                var vm = state.Vm;
                var tree = state.Window.FindControl<ListBox>("Tree")!;
                var bottomNode = vm.Nodes.Last(n => n.IsFolder && !n.IsRecent).Children.Last();
                var bottomContainer = tree.ContainerFromItem(bottomNode) as ListBoxItem;
                var realizedAfterScroll = tree.GetVisualDescendants().OfType<ListBoxItem>().Count();
                Check("offScreenScrollAndFocus",
                    bottomContainer is not null
                    && bottomContainer.IsFocused
                    && realizedAfterScroll < 80);
                diagnostics.Add($"bottomContainer={bottomContainer is not null}, bottomFocused={bottomContainer?.IsFocused}, realizedAfterScroll={realizedAfterScroll}");
                return true;
            });

            var passed = checks.Values.All(v => v);
            return ToolText(
                $"{(passed ? "PASS" : "FAIL")}: connection tree virtualization\n"
                + string.Join("\n", checks.Select(pair => $"{pair.Key}={pair.Value}"))
                + "\n" + string.Join("\n", diagnostics),
                isError: !passed);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                state.Vm.FlushAutoSave();
                state.Vm.StopWatchingForDebug();
                state.Window.Close();
                state.Window.DataContext = null;
                return true;
            });
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }
}
