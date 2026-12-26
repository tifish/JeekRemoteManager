using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;
using JeekRemoteManager.Views;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekRemoteManager;

public partial class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(App));
    private bool _exitRequested;
    private MainWindowViewModel? _vm;

    /// <summary>Current worktree/process identity, exposed for Debug MCP and SmokeTest.</summary>
    public DebugInstanceInfo DebugInstanceInfo => DebugInstanceContext.Info;

    /// <summary>Wall-clock startup milestone breakdown, exposed for Debug MCP.</summary>
    public string StartupTimingSummary => StartupTiming.FormatSummary();

    public override void Initialize()
    {
        StartupTiming.Mark("app_init_start");
        AvaloniaXamlLoader.Load(this);
        StartupTiming.Mark("app_xaml_loaded");
        PasswordImeGuard.Install();
        ScrollBarAutoHideGuard.Install();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        StartupTiming.Mark("framework_init_start");
        Localizer.SetLocalizer(
            new TabLocalizer(Path.Combine(AppContext.BaseDirectory, "Data", "Languages.tab"))
        );
        StartupTiming.Mark("localizer_loaded");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Closing the main window only hides it to the tray; exit happens
            // via the tray's Exit menu.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) => FlushSettingsState();
            if (desktop is IActivatableLifetime activatable)
                activatable.Deactivated += (_, _) => FlushSettingsState();
            // Best-effort last save when the process is about to die on an
            // unhandled exception, so recent UI-state changes are not lost.
            AppDomain.CurrentDomain.UnhandledException += (_, _) =>
            {
                try
                {
                    FlushSettingsState();
                }
                catch
                {
                    // The process is already crashing; never mask the original error.
                }
            };

            // Refresh the per-user MCP adapter and HKCU route off the UI thread so
            // file/mutex/registry work never delays the main window.
            _ = Task.Run(() =>
            {
                try
                {
                    JrmMcpIdentity.Installer.RegisterCurrentInstance(DebugInstanceContext.IsDebugBuild, DebugInstanceContext.WorkspaceRoot);
                }
                catch (Exception ex)
                {
                    // The GUI remains usable, but generated agent configs will report the missing
                    // fixed adapter through the Debug MCP verification tool.
                    Log.ZLogWarning(ex, $"Could not register the fixed MCP adapter");
                }
            });

            var settings = new SettingsService();
            StartupTiming.Mark("settings_loaded");
            DebugInstanceContext.SetConfigRoot(settings.ResolveConfigRoot());
            var store = new ConnectionStore(settings.ResolveConnectionsRoot());
            var launcher = new ConnectionLauncher();
            var master = new MasterKeyService();
            MasterKeyService.Current = master;

            ApplyStoredLanguage(settings);
            ApplyStoredTheme(settings);
            StartupTiming.Mark("theme_language_applied");

            // Unified MCP server (all builds), on a single named pipe. Agents reach it through
            // the fixed per-user JeekRemoteManagerMcp.exe; tools that need the window report
            // awaiting_user until it is up.
            ProductMcpServer.Start();
            desktop.Exit += (_, _) => ProductMcpServer.Stop();
            StartupTiming.Mark("mcp_servers_started");

            // Gate the main window behind the master-password setup/unlock flow.
            _ = StartupAsync(desktop, settings, store, launcher, master);
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Fire-and-forget wrapper: a failure inside the startup sequence used to be
    // swallowed silently, leaving the process alive with no window. Log it and
    // exit instead.
    private async Task StartupAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        SettingsService settings,
        ConnectionStore store,
        ConnectionLauncher launcher,
        MasterKeyService master)
    {
        try
        {
            await UnlockThenStartAsync(desktop, settings, store, launcher, master);
        }
        catch (Exception ex)
        {
            Log.ZLogCritical(ex, $"Startup failed");
            desktop.Shutdown(1);
        }
    }

    /// <summary>
    /// Ensures the master password is unlocked, then builds and shows the main
    /// window. Tries a silent unlock from the local DPAPI cache first; otherwise
    /// asks for the master password (always with confirmation). When saved
    /// encrypted passwords exist, the entered password must decrypt at least one
    /// jrm1 blob. Exits the app if the user cancels.
    /// </summary>
    private async Task UnlockThenStartAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        SettingsService settings,
        ConnectionStore store,
        ConnectionLauncher launcher,
        MasterKeyService master)
    {
        var scriptStore = new RemoteScriptStore(settings.ResolveScriptsRoot());
        var preferredPath = settings.Settings.LastSelectedConnectionPath;
        var unlocked = master.TryUnlockFromCache();
        StartupTiming.Mark("master_cache_unprotected");

        MainWindow? window = null;
        IReadOnlyList<RemoteScriptSuite>? preloadedScripts = null;
        ConnectionFolderSnapshot? preloadedSnapshot = null;

        if (unlocked)
        {
            // Overlap disk I/O + PBKDF2 cache validation off the UI thread with MainWindow
            // construction so neither blocks the other on the cold startup critical path.
            var preloadTask = Task.Run(() =>
            {
                var scripts = scriptStore.LoadAll();
                var snapshot = store.ReadTree();
                var canRead = UnlockedKeyCanReadStoredPasswords(store, snapshot, preferredPath, master);
                return (scripts, snapshot, canRead);
            });

            window = new MainWindow();
            StartupTiming.Mark("window_ctor_done");

            var preload = await preloadTask;
            preloadedScripts = preload.scripts;
            preloadedSnapshot = preload.snapshot;
            if (!preload.canRead)
            {
                master.Lock();
                MasterKeyService.ClearCache();
                unlocked = false;
            }
        }
        StartupTiming.Mark("master_unlock_verified");

        if (!unlocked)
        {
            // The dialog has a single mode (password + confirmation); the title
            // is just a hint. We call it "unlock" when connection files or MFA
            // profiles already exist, "setup" otherwise.
            var firstRun = store.AllConnectionFiles().Count == 0
                && !store.HasAnySshMfaProfiles();
            var (title, prompt) = firstRun
                ? (Localizer.Get("MasterSetupTitle"), Localizer.Get("MasterSetupPrompt"))
                : (Localizer.Get("MasterUnlockTitle"), Localizer.Get("MasterUnlockPrompt"));

            unlocked = await MasterPasswordDialog.ShowAsync(null, title, prompt, password =>
            {
                if (!PasswordCanReadStoredPasswords(store, password))
                    return false;

                master.SetPassword(password);
                return true;
            });
        }

        if (!unlocked)
        {
            desktop.Shutdown();
            return;
        }

        var vm = new MainWindowViewModel(
            store,
            launcher,
            settings,
            scriptStore,
            preloadedScripts,
            preloadedSnapshot);
        StartupTiming.Mark("vm_created");
        if (window is null)
        {
            window = new MainWindow();
            StartupTiming.Mark("window_ctor_done");
        }
        window.DataContext = vm;
        StartupTiming.Mark("window_datacontext_done");
        window.Closing += OnMainWindowClosing;
        desktop.MainWindow = window;
        window.EnsureWindowPositionOnScreen();
        window.Opened += (_, _) => StartupTiming.Mark("window_opened");
        window.Show();
        StartupTiming.Mark("window_show_returned");

        _vm = vm;
        BuildTrayMenu();
        StartupTiming.Mark("tray_icon_ready");
        Program.ActivationRequested += ShowMainWindow;

        // Rebuild the tray menu on language change so its localized labels
        // stay current.
        Localizer.LanguageChanged += (_, _) => BuildTrayMenu();

        Dispatcher.UIThread.Post(() => StartupTiming.Mark("first_render_pass"), DispatcherPriority.Render);
        Dispatcher.UIThread.Post(() =>
        {
            StartupTiming.Mark("first_loaded_idle");
            Log.ZLogInformation($"Startup timing: {StartupTiming.FormatSummary()}");
        }, DispatcherPriority.Loaded);

        // Silent startup check + periodic re-check (both gated by user settings).
        _ = vm.RunBackgroundUpdateChecksAsync();
    }

    private static bool UnlockedKeyCanReadStoredPasswords(
        ConnectionStore store,
        ConnectionFolderSnapshot snapshot,
        string? preferredPath,
        MasterKeyService master) =>
        CanReadStoredPasswords(
            store.EnumerateStoredPasswordBlobs(snapshot, preferredPath),
            blob => master.TryDecryptPassword(blob, out _));

    private static bool PasswordCanReadStoredPasswords(ConnectionStore store, string password) =>
        CanReadStoredPasswords(
            store.EnumerateStoredPasswordBlobs(),
            blob => MasterKeyService.DecryptWithPassword(password, blob) is not null);

    /// <summary>
    /// True when <paramref name="canDecrypt"/> reads at least one stored password, or
    /// when nothing is encrypted at all. Stops at the first success, so the usual case
    /// costs a single key derivation.
    /// </summary>
    private static bool CanReadStoredPasswords(IEnumerable<string> blobs, Func<string, bool> canDecrypt)
    {
        var sawEncrypted = false;
        foreach (var blob in blobs)
        {
            sawEncrypted = true;
            if (canDecrypt(blob))
                return true;
        }

        return !sawEncrypted;
    }


    // Shared with the Debug MCP lifecycle probe so it exercises the actual tray policy.
    internal void OnMainWindowClosing(object? sender, Avalonia.Controls.WindowClosingEventArgs e)
    {
        // Only an ordinary window close means "hide to tray". OS shutdown/logoff
        // and application shutdown must proceed, even when the window is hidden.
        if (_exitRequested
            || e.CloseReason != WindowCloseReason.WindowClosing
            || sender is not Window window)
            return;

        e.Cancel = true;
        window.Hide();
        if (window is MainWindow main)
            main.TrimMemoryForBackground();
    }

    private void OnTrayIconClicked(object? sender, EventArgs e) => ToggleMainWindow();

    private void OnTrayShowClicked(object? sender, EventArgs e) => ShowMainWindow();

    public void RequestExit()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _exitRequested = true;
            FlushSettingsState();
            desktop.Shutdown();
        }
    }

    private void FlushSettingsState()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow is MainWindow window)
            {
                window.FlushCurrentSettingsState();
                return;
            }

            _vm?.SaveLastSelectedConnection();
        }

        // On non-UI threads (e.g. background UnhandledException), flush only the thread-safe
        // SettingsService snapshot without touching UI-affine timers or editor state.
        _vm?.FlushSettings();
    }

    /// <summary>Localized tray labels exposed for Debug MCP verification.</summary>
    public IReadOnlyList<string> TrayMenuHeaders =>
        TrayIcon.GetIcons(this)?.FirstOrDefault()?.Menu?.Items
        .OfType<NativeMenuItem>()
        .Where(item => item is not NativeMenuItemSeparator)
        .Select(item => item.Header ?? string.Empty)
        .ToArray() ?? [];

    private void ShowMainWindow()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (desktop.MainWindow is MainWindow main)
            {
                main.ActivateMainWindow();
                return;
            }

            if (desktop.MainWindow is not Window window)
                return;

            window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
        });
    }

    private void ToggleMainWindow()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (desktop.MainWindow is not Window window)
                return;

            if (window.IsVisible && window.WindowState != WindowState.Minimized)
            {
                window.Hide();
                if (window is MainWindow mainToTrim)
                    mainToTrim.TrimMemoryForBackground();
            }
            else
            {
                if (window is MainWindow main)
                {
                    main.ActivateMainWindow();
                    return;
                }

                window.Show();
                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.Activate();
            }
        });
    }

    /// <summary>
    /// Creates the system-tray icon on demand so it appears together with the main
    /// window rather than early during App.Initialize before unlock and layout finish.
    /// </summary>
    private TrayIcon EnsureTrayIcon()
    {
        var icons = TrayIcon.GetIcons(this);
        var existing = icons?.FirstOrDefault();
        if (existing is not null)
            return existing;

        using var iconStream = Avalonia.Platform.AssetLoader.Open(
            new Uri("avares://JeekRemoteManager/Assets/Icon.ico"));
        var icon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = DebugInstanceContext.DecorateTitle(Localizer.Get("WindowTitle")),
        };
        icon.Clicked += OnTrayIconClicked;

        icons ??= new TrayIcons();
        icons.Add(icon);
        TrayIcon.SetIcons(this, icons);
        return icon;
    }

    /// <summary>
    /// Builds the tray icon's right-click menu from the same shared action list
    /// as the main window, with a tray-specific Show item prepended. Rebuilt on
    /// language changes so the labels stay current.
    /// </summary>
    private void BuildTrayMenu()
    {
        if (_vm is null)
            return;

        var icon = EnsureTrayIcon();
        icon.ToolTipText = DebugInstanceContext.DecorateTitle(Localizer.Get("WindowTitle"));

        var menu = new NativeMenu();

        var show = new NativeMenuItem { Header = Localizer.Get("TrayShow") };
        show.Click += OnTrayShowClicked;
        menu.Items.Add(show);

        foreach (var entry in ApplicationMenuDefinition.Items)
        {
            menu.Items.Add(new NativeMenuItemSeparator());

            var action = entry.Action;
            var item = new NativeMenuItem { Header = Localizer.Get(entry.LocalizationKey) };
            item.Click += (_, _) => InvokeSharedMenuAction(action);
            menu.Items.Add(item);
        }

        icon.Menu = menu;
    }

    /// <summary>
    /// Invokes a shared application-menu action from the tray. Surfaces the main
    /// window first for dialog-owned actions (ShowDialog hangs on a hidden owner).
    /// Exit does not need the window and runs immediately.
    /// </summary>
    private void InvokeSharedMenuAction(ApplicationMenuAction action)
    {
        if (action == ApplicationMenuAction.Exit)
        {
            RequestExit();
            return;
        }

        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        // Tray-invoked commands open dialogs owned by the main window;
        // ShowDialog over a hidden owner hangs, so surface the window first
        // sequentially on the UI thread before invoking the action.
        void Run()
        {
            if (desktop.MainWindow is not MainWindow window)
                return;

            window.ActivateMainWindow();
            window.ExecuteApplicationMenuAction(action);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Run();
        else
            Dispatcher.UIThread.Post(Run);
    }

    private static void ApplyStoredLanguage(SettingsService settings)
    {
        var language = settings.Settings.Language;
        if (string.IsNullOrEmpty(language))
            return;

        if (Localizer.Languages.Contains(language))
            Localizer.Language = language;
    }

    private void ApplyStoredTheme(SettingsService settings)
    {
        RequestedThemeVariant = ThemeVariantFor(settings.Settings.Theme);
        ApplyPalette(WorkspacePalette.FromCode(settings.Settings.Palette));
    }

    internal WorkspacePalette ActivePalette { get; private set; } = WorkspacePalette.All[0];
    private ResourceDictionary? _paletteResources;

    internal void ApplyPalette(WorkspacePalette palette)
    {
        if (_paletteResources is not null && palette == ActivePalette)
            return;

        var resources = palette.CreateResources();
        var merged = Resources.MergedDictionaries;
        if (_paletteResources is null)
            merged.Add(resources);
        else
            merged[merged.IndexOf(_paletteResources)] = resources;
        _paletteResources = resources;
        ActivePalette = palette;

        // Fluent owns the native check marks, radio buttons and text selection.
        var fluent = Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().Single();
        fluent.Palettes[ThemeVariant.Light].Accent = Avalonia.Media.Color.Parse(palette.Light.Accent);
        fluent.Palettes[ThemeVariant.Dark].Accent = Avalonia.Media.Color.Parse(palette.Dark.Accent);
    }

    /// <summary>Temporarily switches the application theme variant without saving settings, exposed for Debug MCP visual verification.</summary>
    public void DebugSetThemeVariant(string? theme) =>
        RequestedThemeVariant = ThemeVariantFor(theme);

    /// <summary>Maps a stored theme string to an Avalonia <see cref="ThemeVariant"/>.
    /// Null / empty / unrecognized values fall back to <see cref="ThemeVariant.Default"/>
    /// (follow system).</summary>
    public static ThemeVariant ThemeVariantFor(string? theme) => theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

}
