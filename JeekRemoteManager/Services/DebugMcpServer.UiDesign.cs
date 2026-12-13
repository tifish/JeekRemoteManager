using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekRemoteManager.Models;
using JeekRemoteManager.ViewModels;
using JeekRemoteManager.Views;
using JeekTools;

namespace JeekRemoteManager.Services;

internal static partial class DebugMcpServer
{
    // Compare window-relative geometry and keyboard/command availability without reading field values.
    private static (Control Control, Point? Origin, Size Size, bool Enabled, bool Focusable, int TabIndex, object? Command)[]
        CaptureThemeLayout(Window window) => window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible && (c is Button or TextBox or ComboBox or TabItem or ListBox or ScrollBar
                || c.Classes.Contains("editor-heading") || c.Classes.Contains("form-card") || c.Classes.Contains("editor-section")
                || c.Classes.Contains("empty-illustration") || c.Classes.Contains("script-label")))
            .Select(c => (c, c.TranslatePoint(default, window), c.Bounds.Size, c.IsEffectivelyEnabled,
                c.Focusable, c.TabIndex, (object?)(c as Button)?.Command))
            .ToArray();

    /// <summary>
    /// Verifies desktop UI design invariants: WCAG AA contrast across Light and Dark themes,
    /// uniform standard/compact control heights, destructive button styling, absence of
    /// unintended horizontal scrollbars in sidebars and editors, empty-state action visibility,
    /// and minimum/wide window resize resilience.
    /// </summary>
    private static async Task<JsonObject> UiDesignAuditCheckAsync(bool screenshots, string? paletteCode)
    {
        if (!DebugInstanceContext.IsDebugBuild)
            return ToolText("Run this probe in a Debug instance.", true);

        var lines = new List<string>();
        var images = new List<JsonObject>();
        var passed = true;

        void Record(bool ok, string message)
        {
            passed &= ok;
            lines.Add($"{(ok ? "ok" : "FAIL")}: {message}");
        }

        // 1. WCAG AA contrast verification across Light and Dark theme dictionaries.
        await OnUiAsync(() =>
        {
            var app = Application.Current;
            if (app is null)
            {
                Record(false, "Application.Current is null.");
                return false;
            }

            var textPairs = new (string Fg, string Bg, double MinRatio)[]
            {
                ("TextPrimaryBrush", "AppBackgroundBrush", 4.5),
                ("TextPrimaryBrush", "EditorCanvasBrush", 4.5),
                ("TextMutedBrush", "EditorCanvasBrush", 4.5),
                ("AccentBrush", "EditorCanvasBrush", 4.5),
                ("AccentBrush", "ChromeSurfaceBrush", 4.5),
                ("TextPrimaryBrush", "ChromeSurfaceBrush", 4.5),
                ("TextPrimaryBrush", "SurfaceBrush", 4.5),
                ("TextPrimaryBrush", "SurfaceAltBrush", 4.5),
                ("TextPrimaryBrush", "PopupSurfaceBrush", 4.5),
                ("TextPrimaryBrush", "InputBackgroundBrush", 4.5),
                ("TextMutedBrush", "InputBackgroundBrush", 4.5),
                ("AccentBrush", "SelectedBrush", 4.5),
                ("AccentBrush", "AccentSoftBrush", 4.5),
                ("AccentForegroundBrush", "AccentHoverBrush", 4.5),
                ("AccentForegroundBrush", "AccentPressedBrush", 4.5),
                ("CommandTextBrush", "CommandActiveBrush", 4.5),
                ("CommandIconBrush", "CommandActiveBrush", 3.0),
                ("DangerBrush", "DangerHoverBrush", 4.5),
                ("DangerBrush", "DangerPressedBrush", 4.5),
                ("TextMutedBrush", "AppBackgroundBrush", 4.5),
                ("TextMutedBrush", "ChromeSurfaceBrush", 4.5),
                ("TextMutedBrush", "SurfaceBrush", 4.5),
                ("TextMutedBrush", "SurfaceAltBrush", 4.5),
                ("AccentBrush", "SurfaceBrush", 4.5),
                ("AccentBrush", "SurfaceAltBrush", 4.5),
                ("AccentForegroundBrush", "AccentFillBrush", 4.5),
                ("TextPrimaryBrush", "ButtonSurfaceBrush", 4.5),
                ("TextPrimaryBrush", "SelectedBrush", 4.5),
                ("TextMutedBrush", "PopupSurfaceBrush", 4.5),
                ("AccentBrush", "InputBackgroundBrush", 4.5),
                ("SuccessBrush", "SurfaceBrush", 4.5),
                ("SuccessBrush", "SurfaceAltBrush", 4.5),
                ("WarningBrush", "SurfaceBrush", 4.5),
                ("WarningBrush", "SurfaceAltBrush", 4.5),
                ("DangerBrush", "SurfaceBrush", 4.5),
                ("DangerBrush", "SurfaceAltBrush", 4.5),
                ("NetDownloadBrush", "SurfaceBrush", 4.5),
                ("NetUploadBrush", "SurfaceBrush", 4.5),
                ("ToolbarKeyIconBrush", "ChromeSurfaceBrush", 3.0),
            };

            foreach (var palette in WorkspacePalette.All)
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                var resources = palette.CreateResources();
                bool Resolve(string key, out object? value) =>
                    resources.TryGetResource(key, variant, out value) || app.TryFindResource(key, variant, out value);

                var failures = new List<string>();
                foreach (var (fgKey, bgKey, minRatio) in textPairs)
                {
                    if (!Resolve(fgKey, out var fgObj) || fgObj is not ISolidColorBrush fgBrush
                        || !Resolve(bgKey, out var bgObj) || bgObj is not ISolidColorBrush bgBrush)
                    {
                        failures.Add($"{fgKey}/{bgKey}=missing");
                        continue;
                    }

                    var ratio = ContrastRatio(fgBrush.Color, bgBrush.Color);
                    if (ratio < minRatio)
                        failures.Add($"{fgKey}({fgBrush.Color}) on {bgKey}({bgBrush.Color})={ratio:F2}<{minRatio:F1}");
                }

                Record(failures.Count == 0,
                    $"contrast[{palette.Code}/{variant.Key}]: {(failures.Count == 0 ? $"all {textPairs.Length} pairs >= WCAG AA" : string.Join("; ", failures))}");
            }

            return true;
        });

        // 2. Uniform control heights and semantic styles in an isolated window.
        await OnUiAsync(() =>
        {
            if (Desktop?.MainWindow is not MainWindow main)
            {
                Record(false, "MainWindow is not available.");
                return false;
            }

            var stdButton = new Button { Content = "Standard" };
            var dangerButton = new Button { Content = "Delete", Classes = { "danger" } };
            var stdText = new TextBox { PlaceholderText = "Sample" };
            var stdCombo = new ComboBox { ItemsSource = new[] { "Option A", "Option B" }, SelectedIndex = 0 };
            var compactText = new TextBox { Text = "Search", Classes = { "compact-input" } };
            var compactCombo = new ComboBox { ItemsSource = new[] { "CLI" }, SelectedIndex = 0, Classes = { "compact-combo" } };
            var compactIcon = new Button { Content = "X", Classes = { "toolbar", "compact-icon-button" } };

            var probe = new Window
            {
                Title = "ui_design_audit_controls",
                Width = 480,
                Height = 200,
                ShowInTaskbar = false,
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Spacing = 12,
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { stdButton, dangerButton, stdText, stdCombo },
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { compactText, compactCombo, compactIcon },
                        },
                    },
                },
            };

            try
            {
                probe.Show(main);
                probe.UpdateLayout();

                var stdHeightsMatch = Math.Abs(stdButton.Bounds.Height - 32) <= 1.0
                                      && Math.Abs(stdText.Bounds.Height - 32) <= 1.0
                                      && Math.Abs(stdCombo.Bounds.Height - 32) <= 1.0
                                      && Math.Abs(stdButton.Bounds.Height - stdText.Bounds.Height) <= 0.5
                                      && Math.Abs(stdCombo.Bounds.Height - stdText.Bounds.Height) <= 0.5;
                Record(stdHeightsMatch,
                    $"standardHeights: Button={stdButton.Bounds.Height:F1}, TextBox={stdText.Bounds.Height:F1}, ComboBox={stdCombo.Bounds.Height:F1}");

                var placeholder = stdText.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(block => block.IsEffectivelyVisible && block.Text == "Sample");
                Record(placeholder?.Opacity == 1, $"placeholder={placeholder?.Name}, opacity={placeholder?.Opacity}");

                var compactHeightsMatch = Math.Abs(compactText.Bounds.Height - 28) <= 0.5
                                          && Math.Abs(compactCombo.Bounds.Height - 28) <= 0.5
                                          && Math.Abs(compactIcon.Bounds.Height - 28) <= 0.5;
                Record(compactHeightsMatch,
                    $"compactHeights: TextBox={compactText.Bounds.Height:F1}, ComboBox={compactCombo.Bounds.Height:F1}, IconBtn={compactIcon.Bounds.Height:F1}");

                var dangerStyled = Application.Current!.TryFindResource("DangerBrush", probe.ActualThemeVariant, out var dObj)
                                   && dObj is ISolidColorBrush expectedDanger
                                   && dangerButton.Foreground is ISolidColorBrush actualDanger
                                   && actualDanger.Color == expectedDanger.Color;
                Record(dangerStyled, $"dangerButtonForeground={dangerButton.Foreground}");

                using var fileVm = new FileBrowserViewModel(() => new LifecycleProbeFileSystemSession(() => { }),
                    _ => { }, "deploy@development.example.internal");
                fileVm.Items.Add(new RemoteFileEntry("example.txt", "/example.txt", false, false, 120, DateTime.Today, "-rw-r--r--"));
                var browser = new FileBrowserView { DataContext = fileVm };
                probe.Content = browser;
                foreach (var width in new[] { 420, 760 })
                {
                    probe.Width = width;
                    probe.UpdateLayout();
                    var fields = browser.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.DataContext is RemoteFileEntry).ToArray();
                    var fileName = fields.FirstOrDefault(t => t.Text == "example.txt");
                    var modified = fields.FirstOrDefault(t => t.Classes.Contains("file-modified"));
                    var permissions = fields.FirstOrDefault(t => t.Classes.Contains("file-permissions"));
                    Record(fileName?.Bounds.Width > 120 && modified?.IsVisible == (width > 460)
                        && (permissions?.Bounds.Width > 0) == (width > 560),
                        $"fileBrowser[{width}]: nameWidth={fileName?.Bounds.Width}, modified={modified?.IsVisible}, permissionsWidth={permissions?.Bounds.Width}");
                }

                // Live MainWindow sidebar horizontal scrollbar hygiene.
                var mainTree = main.FindControl<ListBox>("Tree");
                var mainTreeScroll = mainTree?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                var mainTreeHBar = mainTreeScroll?.GetVisualDescendants().OfType<ScrollBar>()
                    .FirstOrDefault(bar => bar.Orientation == Orientation.Horizontal);
                var mainTreeNoHScroll = mainTree is not null
                                        && ScrollViewer.GetHorizontalScrollBarVisibility(mainTree) == ScrollBarVisibility.Disabled
                                        && mainTreeHBar?.IsVisible != true;
                Record(mainTreeNoHScroll,
                    $"mainTreeNoHorizontalScroll: policy={mainTree?.GetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty)}, hBarVisible={mainTreeHBar?.IsVisible}");
            }
            finally
            {
                probe.Close();
            }

            return true;
        });

        async Task SettleLayoutAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);
            // Wait for brush transitions only when capturing pixels.
            if (screenshots)
                await Task.Delay(350);
        }

        void SwitchTheme(MainWindow window, ThemeVariant theme, string screen)
        {
            var before = CaptureThemeLayout(window);
            window.RequestedThemeVariant = theme;
            window.UpdateLayout();
            var after = CaptureThemeLayout(window);
            Record(window.ActualThemeVariant == theme && before.Length > 0 && before.SequenceEqual(after),
                $"themeLayout[{screen}]: controls={before.Length}/{after.Length}, theme={theme.Key}");
        }

        // 3. Isolated MainWindow resize, empty-state, and long-name resilience test.
        var root = Path.Combine(Path.GetTempPath(), "jrm-ui-audit-" + Guid.NewGuid().ToString("N"));
        MainWindow? isolatedWindow = null;
        MainWindowViewModel? isolatedVm = null;
        try
        {
            await OnUiAsync(() =>
            {
                var settings = new SettingsService(Path.Combine(root, "machine.json"), Path.Combine(root, "roaming.json"));
                settings.Settings.StorageLocation = StorageLocation.CustomDirectory;
                settings.Settings.CustomStoragePath = root;
                settings.Settings.ConnectionPanelWidth = 306;
                var store = new ConnectionStore(settings.ResolveConnectionsRoot());
                store.Save(new Connection
                {
                    Name = "production-cluster-eu-central-very-long-connection-name-001.example.internal",
                    Type = ConnectionType.Ssh,
                    Host = "10.20.30.40",
                    Port = 2222,
                    Username = "deploy",
                }, store.RootPath);

                isolatedVm = new MainWindowViewModel(store, new ConnectionLauncher(), settings);
                isolatedWindow = new MainWindow
                {
                    RequestedThemeVariant = ThemeVariant.Light,
                    DataContext = isolatedVm,
                    ShowInTaskbar = false,
                    Width = 760,
                    Height = 500,
                };
                if (paletteCode is not null)
                    isolatedWindow.Resources.MergedDictionaries.Add(WorkspacePalette.FromCode(paletteCode).CreateResources());
                isolatedWindow.Show();
                isolatedVm.SelectedNode = null;
                isolatedWindow.UpdateLayout();
                return true;
            });

            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);

            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var vm = isolatedVm!;

                // Empty state: helpful action button visible when nothing is selected.
                var emptyBtn = window.FindControl<Button>("EmptyStateNewSshButton");
                Record(emptyBtn?.IsEffectivelyVisible == true,
                    $"emptyStateActionVisible={emptyBtn?.IsEffectivelyVisible}");
                var illustration = window.GetVisualDescendants().OfType<ContentControl>()
                    .Single(c => c.Classes.Contains("empty-illustration"));
                Record(illustration.IsEffectivelyVisible && illustration.Bounds.Height > 0,
                    $"emptyIllustrationHeight={illustration.Bounds.Height:F0}");
                if (screenshots)
                    images.Add(RenderWindow(window).Image);

                var shortcuts = window.FindControl<Border>("EmptyStateCard")?.GetVisualDescendants()
                    .OfType<Button>().Where(button => button.IsEffectivelyVisible).Select(button => button.Command).ToArray();
                Record(shortcuts is not null && shortcuts.SequenceEqual(new System.Windows.Input.ICommand[]
                    { vm.NewSshCommand, vm.NewWslCommand, vm.NewRdpCommand, vm.NewVncCommand }),
                    $"emptyStateProtocolShortcuts={shortcuts?.Length}");

                // Tree horizontal scrollbar stays disabled & hidden even with an 80-char connection name.
                var tree = window.FindControl<ListBox>("Tree");
                var treeHBar = tree?.GetVisualDescendants().OfType<ScrollBar>()
                    .FirstOrDefault(bar => bar.Orientation == Orientation.Horizontal);
                Record(treeHBar?.IsVisible != true,
                    $"isolatedTreeLongNameNoHScroll: hBarVisible={treeHBar?.IsVisible}");

                // Select the long-name SSH connection and check editor scrollbars at MinWidth (760x500).
                vm.SelectedNode = vm.Nodes.First(node => node.IsConnection);
                window.UpdateLayout();
                return true;
            });

            await Dispatcher.UIThread.InvokeAsync(() => true, DispatcherPriority.Background);

            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var editorScroll = window.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(sv => sv.Name == "EditorScrollViewer");
                var editorHBar = editorScroll?.GetVisualDescendants().OfType<ScrollBar>()
                    .FirstOrDefault(bar => bar.Orientation == Orientation.Horizontal);
                var editorNoHScroll = editorScroll is not null
                                      && editorScroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled
                                      && editorHBar?.IsVisible != true;
                Record(editorNoHScroll,
                    $"editorNoHScrollAtMinWidth(760x500): policy={editorScroll?.HorizontalScrollBarVisibility}, hBarVisible={editorHBar?.IsVisible}");

                var commandBar = window.FindControl<Grid>("CommandBar");
                var toolbarBrand = window.FindControl<StackPanel>("ToolbarBrand");
                var toolbarNew = window.FindControl<StackPanel>("ToolbarNew");
                var toolbarTerminal = window.FindControl<StackPanel>("ToolbarTerminal");
                var noToolbarOverlap = toolbarBrand is not null && toolbarNew is not null && toolbarTerminal is not null
                                       && toolbarBrand.Bounds.Right <= toolbarNew.Bounds.Left + 1
                                       && toolbarNew.Bounds.Right <= toolbarTerminal.Bounds.Left + 1;
                Record(noToolbarOverlap,
                    $"commandBarNoOverlapAtMinWidth: compact={commandBar?.Classes.Contains("compact")}, brandRight={toolbarBrand?.Bounds.Right:F0}, new={toolbarNew?.Bounds.Left:F0}..{toolbarNew?.Bounds.Right:F0}, termLeft={toolbarTerminal?.Bounds.Left:F0}");

                var host = editorScroll?.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(box => box.Name == "ConnectionHostBox");
                Record(host?.Bounds.Width >= 144, $"hostWidthAtMinSize={host?.Bounds.Width:F0}");

                var heading = window.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Classes.Contains("editor-heading"));
                var scriptLabel = heading?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("script-label"));
                Record(heading?.Parent == editorScroll?.Parent && scriptLabel?.IsVisible == false,
                    $"fixedHeadingAndCompactActions={scriptLabel?.IsVisible == false}");

                if (screenshots)
                    images.Add(RenderWindow(window).Image);
                SwitchTheme(window, ThemeVariant.Dark, "narrow");
                return true;
            });

            await SettleLayoutAsync();

            JsonObject? narrowDark = null;
            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var host = window.GetVisualDescendants().OfType<TextBox>().First(box => box.Name == "ConnectionHostBox");
                var title = window.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => t.Classes.Contains("page-title") && t.IsEffectivelyVisible);
                var heading = window.GetVisualDescendants().OfType<Grid>().First(g => g.Classes.Contains("editor-heading"));
                var actions = heading.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                Record(host.Bounds.Width >= 144 && title.Bounds.Width > 60 && actions.Length == 2
                    && actions.All(b => b.TranslatePoint(new Point(b.Bounds.Width, 0), heading)?.X <= heading.Bounds.Width + 1),
                    $"darkEditorAtMinWidth: host={host.Bounds.Width:F0}, title={title.Bounds.Width:F0}, actions={actions.Length}");
                if (screenshots)
                    narrowDark = RenderWindow(window).Image;

                window.Width = 1440;
                window.Height = 900;
                window.UpdateLayout();
                return true;
            });

            await SettleLayoutAsync();

            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var toolbarBrand = window.FindControl<StackPanel>("ToolbarBrand");
                var toolbarNew = window.FindControl<StackPanel>("ToolbarNew");
                var toolbarTerminal = window.FindControl<StackPanel>("ToolbarTerminal");
                var wideNoOverlap = toolbarBrand is not null && toolbarNew is not null && toolbarTerminal is not null
                                    && toolbarBrand.Bounds.Right <= toolbarNew.Bounds.Left + 1
                                    && toolbarNew.Bounds.Right <= toolbarTerminal.Bounds.Left + 1;
                var scriptLabel = window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("script-label"));
                Record(scriptLabel?.IsEffectivelyVisible == true, $"wideScriptLabel={scriptLabel?.IsEffectivelyVisible}");
                Record(wideNoOverlap,
                    $"commandBarNoOverlapAtWide(1440x900): brandRight={toolbarBrand?.Bounds.Right:F0}, newRight={toolbarNew?.Bounds.Right:F0}, termLeft={toolbarTerminal?.Bounds.Left:F0}");
                var mark = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("protocol-mark"));
                var icon = mark.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
                var section = window.GetVisualDescendants().OfType<StackPanel>().First(p => p.Classes.Contains("editor-sections"));
                var titleLeft = mark.TranslatePoint(default, window)?.X;
                var groups = section.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Name == "PART_SectionContent" && b.IsEffectivelyVisible).ToArray();
                var sectionLeft = groups.FirstOrDefault()?.TranslatePoint(default, window)?.X;
                Record(groups.Length > 0 && groups.All(b => b.BorderThickness == new Thickness(0, 1, 0, 0)),
                    $"editorSectionDividers={groups.Length}");
                Record(mark.IsEffectivelyVisible && Math.Abs(mark.Bounds.Width - 44) <= 1 && Math.Abs(mark.Bounds.Height - 44) <= 1
                    && icon.Data is not null && titleLeft is not null && sectionLeft is not null
                    && Math.Abs(titleLeft.Value - sectionLeft.Value) <= 1,
                    $"darkEditorAlignment: mark={titleLeft:F1}, sections={sectionLeft:F1}, icon={icon.Tag}");
                if (screenshots)
                {
                    images.Add(RenderWindow(window).Image);
                    images.Add(narrowDark!);
                }
                SwitchTheme(window, ThemeVariant.Light, "wide");

                // Check the applied brushes, including the section template, after live theme switching.
                var layers = new IBrush?[]
                {
                    window.FindControl<Grid>("MainGrid")?.Background,
                    window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("editor-body")).Background,
                    section.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_SectionSurface").Background,
                    section.GetVisualDescendants().OfType<TextBox>().First(b => b.Name == "ConnectionHostBox").Background,
                };
                var colors = layers.OfType<ISolidColorBrush>().Select(b => b.Color).ToArray();
                Record(colors.Length == layers.Length && colors.All(c => c.A == 255)
                    && colors.Zip(colors.Skip(1)).All(pair => RelativeLuminance(pair.First) < RelativeLuminance(pair.Second)),
                    $"lightEditorLayers: chrome, canvas, section, input = {string.Join(", ", colors)}");
                return true;
            });

            // Preserve the original five image positions and append matching wide light views.
            await SettleLayoutAsync();
            var lightWide = await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var image = screenshots ? RenderWindow(window).Image : null;
                isolatedVm!.SelectedNode = null;
                window.UpdateLayout();
                return image;
            });

            await SettleLayoutAsync();
            var lightEmpty = await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var image = screenshots ? RenderWindow(window).Image : null;
                SwitchTheme(window, ThemeVariant.Dark, "empty");
                return image;
            });
            if (screenshots)
            {
                await SettleLayoutAsync();
                images.Add(await OnUiAsync(() => RenderWindow(isolatedWindow!).Image));
                images.Add(lightWide!);
                images.Add(lightEmpty!);
            }

            // Reveal the SSH-only actions in the isolated window without launching a session.
            var wideButtonCount = 0;
            await OnUiAsync(() =>
            {
                isolatedVm!.IsTerminalActive = true;
                isolatedVm.IsSshTerminalActive = true;
                isolatedWindow!.UpdateLayout();
                return true;
            });
            await SettleLayoutAsync();
            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                wideButtonCount = window.FindControl<Grid>("CommandBar")!.GetVisualDescendants()
                    .OfType<Button>().Count(b => b.IsEffectivelyVisible);
                var creation = window.FindControl<StackPanel>("ToolbarNew")!;
                var terminal = window.FindControl<StackPanel>("ToolbarTerminal")!;
                var protocols = creation.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                    .Where(p => p.IsEffectivelyVisible && p.Classes.Contains("workspace-icon"))
                    .Select(p => p.Stroke).OfType<ISolidColorBrush>().Select(b => b.Color).ToArray();
                var actions = terminal.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("toolbar-action-icon"))
                    .Select(t => t.Foreground).OfType<ISolidColorBrush>().Select(b => b.Color).ToArray();
                var globalAi = creation.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("ai"));
                var sessionAi = terminal.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("ai"));
                var sameAi = globalAi.Foreground is ISolidColorBrush first
                    && sessionAi.Foreground is ISolidColorBrush second && first.Color == second.Color;
                var strip = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("command-strip"));
                var backgrounds = strip.Background is LinearGradientBrush gradient
                    && window.TryFindResource("CommandActiveBrush", window.ActualThemeVariant, out var brush)
                    && brush is ISolidColorBrush active
                    ? gradient.GradientStops.Select(stop => stop.Color).Append(active.Color).ToArray()
                    : Array.Empty<Color>();
                var minimum = protocols.Concat(actions).SelectMany(icon => backgrounds.Select(bg => ContrastRatio(icon, bg)))
                    .DefaultIfEmpty().Min();
                Record(protocols.Distinct().Count() == 5 && actions.Distinct().Count() == 8 && sameAi && minimum >= 3,
                    $"darkToolbarIcons: creation={string.Join(",", protocols)}, terminal={string.Join(",", actions)}, sameAi={sameAi}, minContrast={minimum:F2}");
                if (screenshots)
                    images.Add(RenderWindow(window).Image);
                window.Width = 760;
                window.Height = 500;
                window.UpdateLayout();
                return true;
            });
            await SettleLayoutAsync();
            await OnUiAsync(() =>
            {
                var window = isolatedWindow!;
                var bar = window.FindControl<Grid>("CommandBar")!;
                var buttons = bar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                var bounds = buttons.Select(b => new Rect(b.TranslatePoint(default, bar)!.Value, b.Bounds.Size))
                    .OrderBy(rect => rect.X).ToArray();
                var fits = bounds.Length > 0 && bounds[0].Left >= -1 && bounds[^1].Right <= bar.Bounds.Width + 1
                    && bounds.Zip(bounds.Skip(1)).All(pair => pair.First.Right <= pair.Second.Left + 1);
                Record(bar.Classes.Contains("compact") && bounds.Length == wideButtonCount && fits,
                    $"compactSshToolbar: buttons={bounds.Length}/{wideButtonCount}, fit={fits}, width={bar.Bounds.Width:F0}");
                if (screenshots)
                    images.Add(RenderWindow(window).Image);
                SwitchTheme(window, ThemeVariant.Light, "compactSshToolbar");
                return true;
            });
        }
        finally
        {
            await OnUiAsync(() =>
            {
                isolatedVm?.StopWatchingForDebug();
                isolatedWindow?.Close();
                if (isolatedWindow is not null)
                    isolatedWindow.DataContext = null;
                return true;
            });
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) { }
            }
        }

        var result = ToolText(
            $"{(passed ? "PASS" : "FAIL")}: UI design audit\n" + string.Join("\n", lines),
            isError: !passed);
        foreach (var image in images)
            result["content"]!.AsArray().Add((JsonNode)image);
        return result;
    }

    private static double ContrastRatio(Color foreground, Color background)
    {
        var l1 = RelativeLuminance(foreground);
        var l2 = RelativeLuminance(background);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }
}
