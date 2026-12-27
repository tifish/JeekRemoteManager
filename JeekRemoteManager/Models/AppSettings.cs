using System.Collections.Generic;
using JeekTools;

namespace JeekRemoteManager.Models;

/// <summary>
/// How the AI panel launches the selected agent.
/// <see cref="Cli"/> embeds ConPTY in the side panel (default);
/// <see cref="WindowsTerminal"/> opens the CLI in Windows Terminal;
/// <see cref="Desktop"/> opens the agent's native desktop surface.
/// </summary>
public enum AgentCliRunMode
{
    /// <summary>In-app ConPTY side panel (default).</summary>
    Cli = 0,

    /// <summary>Launch the agent CLI inside Windows Terminal.</summary>
    WindowsTerminal = 1,

    /// <summary>
    /// Open the workspace folder in an IDE (Antigravity).
    /// </summary>
    Ide = 3,

    /// <summary>Open the agent's desktop app on the workspace folder.</summary>
    Desktop = 2,

    /// <summary>In-app native ACP chat panel.</summary>
    Acp = 4,

    /// <summary>In-app direct API-key LLM chat panel (OpenAI-compatible / Anthropic).</summary>
    Api = 5,
}

/// <summary>In-memory view of all persisted application settings.</summary>
public class AppSettings
{
    public StorageLocation StorageLocation { get; set; } = StorageLocation.UserDirectory;

    /// <summary>Base directory for <see cref="StorageLocation.CustomDirectory"/>.
    /// Config lives under this path, with connection and script data in
    /// "Config\Connections"/"Config\Scripts". Null/blank when no custom
    /// location has been chosen.</summary>
    public string? CustomStoragePath { get; set; }

    /// <summary>UI language code ("en", "zh"). Null = follow system culture.</summary>
    public string? Language { get; set; }

    /// <summary>UI theme ("Light", "Dark"). Null = follow system theme.</summary>
    public string? Theme { get; set; }

    /// <summary>Workspace color palette, independent of UI brightness and terminal colors.</summary>
    public string? Palette { get; set; }

    /// <summary>Main window width in device-independent pixels. Null = default size.</summary>
    public double? MainWindowWidth { get; set; }

    /// <summary>Main window height in device-independent pixels. Null = default size.</summary>
    public double? MainWindowHeight { get; set; }

    /// <summary>Main window top-left X in physical pixels. Null = let the OS place it.</summary>
    public int? MainWindowX { get; set; }

    /// <summary>Main window top-left Y in physical pixels. Null = let the OS place it.</summary>
    public int? MainWindowY { get; set; }

    /// <summary>Whether the main window was maximized when the app last ran.</summary>
    public bool MainWindowMaximized { get; set; }

    /// <summary>Width of the connection tree panel, in device-independent pixels.</summary>
    public double ConnectionPanelWidth { get; set; } = 306;

    /// <summary>Maximum wrapped tab-header rows per page (machine-local).</summary>
    public int TerminalTabMaxRows { get; set; } = 5;

    /// <summary>Whether the connection tree panel is collapsed to a toolbar strip.</summary>
    public bool ConnectionPanelCollapsed { get; set; }
    public bool ShowTabsInSidebar { get; set; }

    /// <summary>Whether to silently check for updates a few seconds after launch.</summary>
    public bool CheckUpdateOnStartup { get; set; } = true;

    /// <summary>
    /// How often to check for updates while the app is running, in hours.
    /// 0 disables the periodic check; the startup check is independent.
    /// </summary>
    public int UpdateCheckIntervalHours { get; set; } = 24;

    // Saved connection passwords are self-contained jrm1 blobs in the connection
    // files. The DPAPI cache managed by MasterKeyService is machine-local only
    // and is intentionally not stored here.

    /// <summary>Recently-used connection file paths, most-recent first.</summary>
    public List<string> RecentConnectionPaths { get; set; } = new();

    /// <summary>Connection file path that was selected when the app last ran.</summary>
    public string? LastSelectedConnectionPath { get; set; }

    /// <summary>Whether the "Recent" group at the top of the tree is expanded.</summary>
    public bool RecentExpanded { get; set; } = true;

    /// <summary>Absolute paths of folders the user has collapsed in the tree.
    /// Folders not listed here default to expanded, so the set stays small and
    /// new folders appear open. Restored on startup to persist the tree's
    /// expand/collapse state across runs.</summary>
    public List<string> CollapsedFolderPaths { get; set; } = new();

    /// <summary>Terminal font size in points, adjustable from the toolbar.</summary>
    public int TerminalFontSize { get; set; } = 14;

    /// <summary>Terminal font family. Null = the default mono font.</summary>
    public string? TerminalFontFamily { get; set; }

    /// <summary>Terminal color scheme name (see <see cref="Services.TerminalAppearance.Schemes"/>).</summary>
    public string TerminalColorScheme { get; set; } = Services.TerminalAppearance.DefaultSchemeName;

    /// <summary>Lines of history each new terminal keeps.</summary>
    public int TerminalScrollbackLines { get; set; } = Services.TerminalAppearance.DefaultScrollbackLines;

    /// <summary>Width of the in-terminal AI assistant panel, in device-independent pixels.</summary>
    public double AiPanelWidth { get; set; } = 380;

    /// <summary>Height of the in-terminal SFTP file browser panel, in device-independent pixels.</summary>
    public double FileBrowserPanelHeight { get; set; } = 260;

    /// <summary>Width of the in-terminal server monitor panel, in device-independent pixels.</summary>
    public double MonitorPanelWidth { get; set; } = 260;

    /// <summary>Editor executable used by the file browser's remote editing (F4).
    /// Null/blank = open with the system file association.</summary>
    public string? FileBrowserEditorPath { get; set; }

    /// <summary>AI panel: provider ID or legacy label. Null selects the first available provider.</summary>
    public string? AiProvider { get; set; }

    /// <summary>
    /// AI panel launch mode for agents that offer a desktop surface as well (CLI / Windows
    /// Terminal / Desktop). Agents without one use <see cref="AiGrokRunMode"/> so their choice
    /// never overwrites a Desktop preference, and single-mode agents store nothing at all.
    /// </summary>
    public AgentCliRunMode AiRunMode { get; set; } = AgentCliRunMode.Cli;

    /// <summary>
    /// AI panel launch mode for agents with no desktop surface (CLI / Windows Terminal only).
    /// Named for Grok, the first such agent, and kept under that name so existing settings survive.
    /// Kept separate from <see cref="AiRunMode"/> because the option sets differ.
    /// </summary>
    public AgentCliRunMode AiGrokRunMode { get; set; } = AgentCliRunMode.Cli;

    /// <summary>AI panel: hide the SSH terminal while the AI side panel is open.</summary>
    public bool AiHideSshTerminal { get; set; }

    /// <summary>Open the in-terminal AI panel after every SSH login (global, not
    /// per-connection). Off by default; toggling the panel itself does not change it.</summary>
    public bool AiAutoOpenPanel { get; set; }

    /// <summary>
    /// Last project folder chosen in the MCP write dialog. Machine-local because it is
    /// a path on this computer. Null/blank when none has been picked yet.
    /// </summary>
    public string? LastMcpProjectDirectory { get; set; }

    /// <summary>
    /// Catalog relative paths written by the last successful MCP dialog Write.
    /// Used by the "Last used" button. Empty when nothing has been written yet.
    /// </summary>
    public List<string> LastMcpWrittenTargetPaths { get; set; } = new();

    /// <summary>
    /// Whether the application-wide MCP write dialog last used Global scope (true)
    /// or Project folder scope (false). Defaults to Global so agents work in any session.
    /// </summary>
    public bool LastMcpWriteGlobal { get; set; } = true;

    /// <summary>
    /// Global catalog IDs written by the last successful global MCP dialog Write.
    /// Used by the "Last used" button in Global scope.
    /// </summary>
    public List<string> LastMcpGlobalWrittenTargetIds { get; set; } = new();

}

/// <summary>Settings that are bound to this Windows account and machine.
/// Window/panel layout and local executable paths live here — they depend on
/// this machine's screens and installed programs, so they must not roam.</summary>
public class MachineAppSettings
{
    public StorageLocation StorageLocation { get; set; } = StorageLocation.UserDirectory;

    /// <summary>Base directory for <see cref="StorageLocation.CustomDirectory"/>.</summary>
    public string? CustomStoragePath { get; set; }

    /// <summary>Main window width in device-independent pixels. Null = default size.</summary>
    public double? MainWindowWidth { get; set; }

    /// <summary>Main window height in device-independent pixels. Null = default size.</summary>
    public double? MainWindowHeight { get; set; }

    /// <summary>Main window top-left X in physical pixels. Null = let the OS place it.</summary>
    public int? MainWindowX { get; set; }

    /// <summary>Main window top-left Y in physical pixels. Null = let the OS place it.</summary>
    public int? MainWindowY { get; set; }

    /// <summary>Whether the main window was maximized when the app last ran.</summary>
    public bool MainWindowMaximized { get; set; }

    /// <summary>Width of the connection tree panel, in device-independent pixels.</summary>
    public double ConnectionPanelWidth { get; set; } = 306;

    /// <summary>Maximum wrapped tab-header rows per page (machine-local).</summary>
    public int TerminalTabMaxRows { get; set; } = 5;

    /// <summary>Whether the connection tree panel is collapsed to a toolbar strip.</summary>
    public bool ConnectionPanelCollapsed { get; set; }
    public bool ShowTabsInSidebar { get; set; }

    /// <summary>Recently-used connection file paths, most-recent first.</summary>
    public List<string> RecentConnectionPaths { get; set; } = new();

    /// <summary>Connection file path that was selected when the app last ran.</summary>
    public string? LastSelectedConnectionPath { get; set; }

    /// <summary>Whether the "Recent" group at the top of the tree is expanded.</summary>
    public bool RecentExpanded { get; set; } = true;

    /// <summary>Absolute paths of folders the user has collapsed in the tree.</summary>
    public List<string> CollapsedFolderPaths { get; set; } = new();

    /// <summary>Width of the in-terminal AI assistant panel, in device-independent pixels.</summary>
    public double AiPanelWidth { get; set; } = 380;

    /// <summary>Height of the in-terminal SFTP file browser panel, in device-independent pixels.</summary>
    public double FileBrowserPanelHeight { get; set; } = 260;

    /// <summary>Width of the in-terminal server monitor panel, in device-independent pixels.</summary>
    public double MonitorPanelWidth { get; set; } = 260;

    /// <summary>Editor executable used by the file browser's remote editing (F4).
    /// A local program path, so machine-bound. Null/blank = system file association.</summary>
    public string? FileBrowserEditorPath { get; set; }

    /// <summary>
    /// AI panel launch mode for desktop-capable agents. Machine-bound: Windows Terminal,
    /// desktop executables, and protocol handlers may not exist on another machine.
    /// </summary>
    public AgentCliRunMode AiRunMode { get; set; } = AgentCliRunMode.Cli;

    /// <summary>
    /// AI panel launch mode for terminal-only agents (CLI / Windows Terminal only).
    /// Kept under the historical name so existing settings survive.
    /// </summary>
    public AgentCliRunMode AiGrokRunMode { get; set; } = AgentCliRunMode.Cli;

    /// <summary>AI panel: hide the SSH terminal while the AI side panel is open.</summary>
    public bool AiHideSshTerminal { get; set; }

    /// <summary>Open the in-terminal AI panel after every SSH login. Off by default.</summary>
    public bool AiAutoOpenPanel { get; set; }

    /// <summary>Last project folder chosen in the MCP write dialog (a local path).</summary>
    public string? LastMcpProjectDirectory { get; set; }

    /// <summary>Catalog relative paths from the last successful MCP dialog Write.</summary>
    public List<string> LastMcpWrittenTargetPaths { get; set; } = new();

    /// <summary>Whether the application-wide MCP write dialog last used Global scope.</summary>
    public bool LastMcpWriteGlobal { get; set; } = true;

    /// <summary>Global catalog IDs from the last successful global MCP dialog Write.</summary>
    public List<string> LastMcpGlobalWrittenTargetIds { get; set; } = new();

}

/// <summary>Machine-independent preferences stored with the selected storage mode.</summary>
public class RoamingAppSettings
{
    /// <summary>UI language code ("en", "zh"). Null = follow system culture.</summary>
    public string? Language { get; set; }

    /// <summary>UI theme ("Light", "Dark"). Null = follow system theme.</summary>
    public string? Theme { get; set; }

    /// <summary>Workspace color palette, independent of UI brightness and terminal colors.</summary>
    public string? Palette { get; set; }

    /// <summary>Whether to silently check for updates a few seconds after launch.</summary>
    public bool CheckUpdateOnStartup { get; set; } = true;

    /// <summary>
    /// How often to check for updates while the app is running, in hours.
    /// 0 disables the periodic check; the startup check is independent.
    /// </summary>
    public int UpdateCheckIntervalHours { get; set; } = 24;

    /// <summary>Terminal font size in points, adjustable from the toolbar.</summary>
    public int TerminalFontSize { get; set; } = 14;

    /// <summary>Terminal font family. Null = the default mono font.</summary>
    public string? TerminalFontFamily { get; set; }

    /// <summary>Terminal color scheme name.</summary>
    public string TerminalColorScheme { get; set; } = Services.TerminalAppearance.DefaultSchemeName;

    /// <summary>Lines of history each new terminal keeps.</summary>
    public int TerminalScrollbackLines { get; set; } = Services.TerminalAppearance.DefaultScrollbackLines;

    /// <summary>AI panel: provider ID or legacy label. Null selects the first available provider.</summary>
    public string? AiProvider { get; set; }

}

/// <summary>Outcome of the Settings dialog. <see cref="Language"/> and <see cref="Theme"/>
/// are null when "follow system" is chosen.</summary>
public record SettingsDialogResult(
    StorageLocation StorageLocation,
    string? CustomStoragePath,
    string? Language,
    string? Theme,
    bool CheckUpdateOnStartup,
    int UpdateCheckIntervalHours,
    string? FileBrowserEditorPath,
    Services.TerminalAppearanceSettings Terminal,
    string? Palette = null);
