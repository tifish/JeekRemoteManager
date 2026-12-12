using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using JeekRemoteManager.Models;
using JeekTools;

namespace JeekRemoteManager.Services;

/// <summary>
/// Loads and saves app settings split by roaming behavior, on top of the
/// generic <see cref="SettingsStorage"/> path scheme and
/// <see cref="JsonSettingsFile"/> merge/write machinery from JeekTools.
///
/// Machine-local state always lives under %LOCALAPPDATA%\JeekRemoteManager\Config.
/// Roaming preferences live in the active storage Config folder, alongside
/// connection and custom script data.
/// </summary>
public class SettingsService
{
    private static readonly SettingsStorage Storage = new("JeekRemoteManager");

    /// <summary>The machine-local settings file.</summary>
    public static string DefaultMachineSettingsPath => Storage.MachineSettingsPath;

    /// <summary>The default roaming settings file under %APPDATA%.</summary>
    public static string DefaultRoamingSettingsPath => ResolveSettingsPath(StorageLocation.UserDirectory);

    /// <summary>True when startup will use the executable directory for roaming data.</summary>
    public static bool IsPortable => Storage.IsPortable;

    private string _lastSavedMachineJson;
    private string _lastSavedRoamingJson;
    private string _lastSavedRoamingPath;
    private MachineAppSettings _baseMachineSettings;
    private RoamingAppSettings _baseRoamingSettings;
    private readonly string? _roamingSettingsPathOverride;

    public SettingsService(string? machineSettingsPath = null, string? roamingSettingsPath = null)
    {
        MachineSettingsPath = machineSettingsPath ?? DefaultMachineSettingsPath;

        var legacySettings = LoadAppSettings(MachineSettingsPath, out var machineFileLoaded);
        var machineSettings = machineFileLoaded
            ? ToMachineSettings(legacySettings)
            : new MachineAppSettings();
        NormalizeMachineSettings(machineSettings);

        var fallbackRoamingSettings = machineFileLoaded
            ? ToRoamingSettings(legacySettings)
            : new RoamingAppSettings();

        _roamingSettingsPathOverride = roamingSettingsPath;
        RoamingSettingsPath = roamingSettingsPath
            ?? ResolveSettingsPath(Storage.ResolveEffectiveLocation(machineSettings.StorageLocation), machineSettings.CustomStoragePath);
        var legacyClaudeEndpointsPresent =
            TryReadJsonObject(RoamingSettingsPath)?.ContainsKey("AiEndpoints") == true;
        var roamingSettings = LoadRoamingSettings(RoamingSettingsPath, fallbackRoamingSettings);
        NormalizeRoamingSettings(roamingSettings);

        var preMigrationMachineSettings = JsonSettingsFile.Clone(
            machineSettings, RemoteManagerJsonContext.Default.MachineAppSettings);
        var migratedMachineSettings = TryAdoptLegacyRoamingLayoutSettings(
            machineSettings, MachineSettingsPath, RoamingSettingsPath);
        if (migratedMachineSettings is not null)
        {
            NormalizeMachineSettings(migratedMachineSettings);
            machineSettings = migratedMachineSettings;
        }

        Settings = MergeSettings(machineSettings, roamingSettings);
        NormalizeSettings(Settings);

        // After a migration the baseline stays at the pre-migration disk state so
        // the immediate save below writes the adopted values through the merge.
        // The baseline is cloned so it never shares List instances with Settings:
        // in-place mutations (e.g. the Recent list) must diff against it, and an
        // aliased baseline would mutate along and make every change look unchanged.
        _baseMachineSettings = migratedMachineSettings is not null
            ? preMigrationMachineSettings
            : JsonSettingsFile.Clone(ToMachineSettings(Settings), RemoteManagerJsonContext.Default.MachineAppSettings);
        _baseRoamingSettings = JsonSettingsFile.Clone(
            ToRoamingSettings(Settings), RemoteManagerJsonContext.Default.RoamingAppSettings);
        _lastSavedMachineJson = JsonSettingsFile.Serialize(
            _baseMachineSettings, RemoteManagerJsonContext.Default.MachineAppSettings);
        _lastSavedRoamingPath = CurrentRoamingSettingsPath();
        // Force one normalized rewrite when an older build left Claude gateway credentials
        // behind. The typed settings model already ignores that retired field; the rewrite
        // removes its orphaned encrypted keys from disk while preserving current preferences.
        _lastSavedRoamingJson = legacyClaudeEndpointsPresent
            ? ""
            : JsonSettingsFile.Serialize(_baseRoamingSettings, RemoteManagerJsonContext.Default.RoamingAppSettings);

        if (migratedMachineSettings is not null || legacyClaudeEndpointsPresent)
            SaveIfChanged();
    }

    /// <summary>
    /// Machine-bound keys that historically lived in the roaming settings file
    /// (panel layout sizes, editor path, AI run modes). Used once at startup to
    /// carry existing values over to the machine-local file.
    /// </summary>
    private static readonly string[] LegacyRoamingLayoutKeys =
    [
        nameof(MachineAppSettings.AiPanelWidth),
        nameof(MachineAppSettings.FileBrowserPanelHeight),
        nameof(MachineAppSettings.MonitorPanelWidth),
        nameof(MachineAppSettings.FileBrowserEditorPath),
        nameof(MachineAppSettings.AiRunMode),
        nameof(MachineAppSettings.AiGrokRunMode),
        nameof(MachineAppSettings.AiHideSshTerminal),
    ];

    /// <summary>
    /// One-time upgrade for settings that moved from the roaming file to the
    /// machine-local file: any moved key the machine file does not define yet is
    /// adopted from the roaming file, so users keep their existing values.
    /// Returns the adopted settings, or null when nothing needed migrating.
    /// </summary>
    private static MachineAppSettings? TryAdoptLegacyRoamingLayoutSettings(
        MachineAppSettings machineSettings,
        string machineSettingsPath,
        string roamingSettingsPath)
    {
        var roamingJson = TryReadJsonObject(roamingSettingsPath);
        if (roamingJson is null)
            return null;

        var machineJson = TryReadJsonObject(machineSettingsPath);
        if (JsonSerializer.SerializeToNode(
                machineSettings, RemoteManagerJsonContext.Default.MachineAppSettings) is not JsonObject machineNode)
            return null;

        var adopted = false;
        foreach (var key in LegacyRoamingLayoutKeys)
        {
            if (machineJson?.ContainsKey(key) == true)
                continue;
            if (!roamingJson.TryGetPropertyValue(key, out var value) || value is null)
                continue;
            machineNode[key] = value.DeepClone();
            adopted = true;
        }

        if (!adopted)
            return null;

        try
        {
            return machineNode.Deserialize(RemoteManagerJsonContext.Default.MachineAppSettings);
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject? TryReadJsonObject(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Compatibility property for callers that report the settings path.</summary>
    public string SettingsPath => MachineSettingsPath;

    public string MachineSettingsPath { get; }

    public string RoamingSettingsPath { get; private set; }

    public AppSettings Settings { get; private set; }

    public StorageLocation CurrentStorageLocation =>
        Storage.ResolveEffectiveLocation(Settings.StorageLocation);

    private static AppSettings LoadAppSettings(string path, out bool loaded)
    {
        loaded = JsonSettingsFile.TryLoad(path, RemoteManagerJsonContext.Default.AppSettings, out AppSettings settings);
        return loaded ? settings : new AppSettings();
    }

    private static RoamingAppSettings LoadRoamingSettings(
        string path,
        RoamingAppSettings fallback)
    {
        if (JsonSettingsFile.TryLoad(path, RemoteManagerJsonContext.Default.RoamingAppSettings, out RoamingAppSettings roamingSettings))
            return roamingSettings;

        return fallback;
    }

    private static AppSettings MergeSettings(
        MachineAppSettings machineSettings,
        RoamingAppSettings roamingSettings) => new()
        {
            StorageLocation = machineSettings.StorageLocation,
            CustomStoragePath = machineSettings.CustomStoragePath,
            MainWindowWidth = machineSettings.MainWindowWidth,
            MainWindowHeight = machineSettings.MainWindowHeight,
            MainWindowX = machineSettings.MainWindowX,
            MainWindowY = machineSettings.MainWindowY,
            MainWindowMaximized = machineSettings.MainWindowMaximized,
            ConnectionPanelWidth = machineSettings.ConnectionPanelWidth,
            TerminalTabMaxRows = machineSettings.TerminalTabMaxRows,
            ConnectionPanelCollapsed = machineSettings.ConnectionPanelCollapsed,
            RecentConnectionPaths = machineSettings.RecentConnectionPaths,
            LastSelectedConnectionPath = machineSettings.LastSelectedConnectionPath,
            RecentExpanded = machineSettings.RecentExpanded,
            CollapsedFolderPaths = machineSettings.CollapsedFolderPaths,
            AiPanelWidth = machineSettings.AiPanelWidth,
            FileBrowserPanelHeight = machineSettings.FileBrowserPanelHeight,
            MonitorPanelWidth = machineSettings.MonitorPanelWidth,
            FileBrowserEditorPath = machineSettings.FileBrowserEditorPath,
            AiRunMode = machineSettings.AiRunMode,
            AiGrokRunMode = machineSettings.AiGrokRunMode,
            AiHideSshTerminal = machineSettings.AiHideSshTerminal,
            AiAutoOpenPanel = machineSettings.AiAutoOpenPanel,
            LastMcpProjectDirectory = machineSettings.LastMcpProjectDirectory,
            LastMcpWrittenTargetPaths = machineSettings.LastMcpWrittenTargetPaths ?? new List<string>(),
            LastMcpWriteGlobal = machineSettings.LastMcpWriteGlobal,
            LastMcpGlobalWrittenTargetIds = machineSettings.LastMcpGlobalWrittenTargetIds ?? new List<string>(),
            Language = roamingSettings.Language,
            Theme = roamingSettings.Theme,
            Palette = roamingSettings.Palette,
            CheckUpdateOnStartup = roamingSettings.CheckUpdateOnStartup,
            UpdateCheckIntervalHours = roamingSettings.UpdateCheckIntervalHours,
            TerminalFontSize = roamingSettings.TerminalFontSize,
            TerminalFontFamily = roamingSettings.TerminalFontFamily,
            TerminalColorScheme = roamingSettings.TerminalColorScheme,
            TerminalScrollbackLines = roamingSettings.TerminalScrollbackLines,
            AiProvider = roamingSettings.AiProvider,
        };

    private static MachineAppSettings ToMachineSettings(AppSettings settings)
    {
        var machineSettings = new MachineAppSettings
        {
            StorageLocation = settings.StorageLocation,
            CustomStoragePath = settings.CustomStoragePath,
            MainWindowWidth = settings.MainWindowWidth,
            MainWindowHeight = settings.MainWindowHeight,
            MainWindowX = settings.MainWindowX,
            MainWindowY = settings.MainWindowY,
            MainWindowMaximized = settings.MainWindowMaximized,
            ConnectionPanelWidth = settings.ConnectionPanelWidth,
            TerminalTabMaxRows = settings.TerminalTabMaxRows,
            ConnectionPanelCollapsed = settings.ConnectionPanelCollapsed,
            RecentConnectionPaths = settings.RecentConnectionPaths ?? new List<string>(),
            LastSelectedConnectionPath = settings.LastSelectedConnectionPath,
            RecentExpanded = settings.RecentExpanded,
            CollapsedFolderPaths = settings.CollapsedFolderPaths ?? new List<string>(),
            AiPanelWidth = settings.AiPanelWidth,
            FileBrowserPanelHeight = settings.FileBrowserPanelHeight,
            MonitorPanelWidth = settings.MonitorPanelWidth,
            FileBrowserEditorPath = settings.FileBrowserEditorPath,
            AiRunMode = settings.AiRunMode,
            AiGrokRunMode = settings.AiGrokRunMode,
            AiHideSshTerminal = settings.AiHideSshTerminal,
            AiAutoOpenPanel = settings.AiAutoOpenPanel,
            LastMcpProjectDirectory = settings.LastMcpProjectDirectory,
            LastMcpWrittenTargetPaths = settings.LastMcpWrittenTargetPaths ?? new List<string>(),
            LastMcpWriteGlobal = settings.LastMcpWriteGlobal,
            LastMcpGlobalWrittenTargetIds = settings.LastMcpGlobalWrittenTargetIds ?? new List<string>(),
        };
        NormalizeMachineSettings(machineSettings);
        return machineSettings;
    }

    private static RoamingAppSettings ToRoamingSettings(AppSettings settings)
    {
        var roamingSettings = new RoamingAppSettings
        {
            Language = settings.Language,
            Theme = settings.Theme,
            Palette = settings.Palette,
            CheckUpdateOnStartup = settings.CheckUpdateOnStartup,
            UpdateCheckIntervalHours = settings.UpdateCheckIntervalHours,
            TerminalFontSize = settings.TerminalFontSize,
            TerminalFontFamily = settings.TerminalFontFamily,
            TerminalColorScheme = settings.TerminalColorScheme,
            TerminalScrollbackLines = settings.TerminalScrollbackLines,
            AiProvider = settings.AiProvider,
        };
        NormalizeRoamingSettings(roamingSettings);
        return roamingSettings;
    }

    private static void NormalizeSettings(AppSettings settings)
    {
        var machineSettings = ToMachineSettings(settings);
        var roamingSettings = ToRoamingSettings(settings);
        var normalized = MergeSettings(machineSettings, roamingSettings);

        settings.StorageLocation = normalized.StorageLocation;
        settings.CustomStoragePath = normalized.CustomStoragePath;
        settings.MainWindowWidth = normalized.MainWindowWidth;
        settings.MainWindowHeight = normalized.MainWindowHeight;
        settings.MainWindowX = normalized.MainWindowX;
        settings.MainWindowY = normalized.MainWindowY;
        settings.MainWindowMaximized = normalized.MainWindowMaximized;
        settings.ConnectionPanelWidth = normalized.ConnectionPanelWidth;
        settings.TerminalTabMaxRows = normalized.TerminalTabMaxRows;
        settings.ConnectionPanelCollapsed = normalized.ConnectionPanelCollapsed;
        settings.RecentConnectionPaths = normalized.RecentConnectionPaths;
        settings.LastSelectedConnectionPath = normalized.LastSelectedConnectionPath;
        settings.RecentExpanded = normalized.RecentExpanded;
        settings.CollapsedFolderPaths = normalized.CollapsedFolderPaths;
        settings.AiPanelWidth = normalized.AiPanelWidth;
        settings.FileBrowserPanelHeight = normalized.FileBrowserPanelHeight;
        settings.MonitorPanelWidth = normalized.MonitorPanelWidth;
        settings.FileBrowserEditorPath = normalized.FileBrowserEditorPath;
        settings.AiRunMode = normalized.AiRunMode;
        settings.AiGrokRunMode = normalized.AiGrokRunMode;
        settings.AiHideSshTerminal = normalized.AiHideSshTerminal;
        settings.AiAutoOpenPanel = normalized.AiAutoOpenPanel;
        settings.LastMcpProjectDirectory = normalized.LastMcpProjectDirectory;
        settings.LastMcpWrittenTargetPaths = normalized.LastMcpWrittenTargetPaths;
        settings.LastMcpWriteGlobal = normalized.LastMcpWriteGlobal;
        settings.LastMcpGlobalWrittenTargetIds = normalized.LastMcpGlobalWrittenTargetIds;
        settings.Language = normalized.Language;
        settings.Theme = normalized.Theme;
        settings.Palette = normalized.Palette;
        settings.CheckUpdateOnStartup = normalized.CheckUpdateOnStartup;
        settings.UpdateCheckIntervalHours = normalized.UpdateCheckIntervalHours;
        settings.TerminalFontSize = normalized.TerminalFontSize;
        settings.TerminalFontFamily = normalized.TerminalFontFamily;
        settings.TerminalColorScheme = normalized.TerminalColorScheme;
        settings.TerminalScrollbackLines = normalized.TerminalScrollbackLines;
        settings.AiProvider = normalized.AiProvider;
    }

    private static void NormalizeMachineSettings(MachineAppSettings settings)
    {
        settings.StorageLocation = Storage.NormalizeLocation(settings.StorageLocation);
        if (string.IsNullOrWhiteSpace(settings.CustomStoragePath))
            settings.CustomStoragePath = null;
        if (settings.StorageLocation == StorageLocation.CustomDirectory && settings.CustomStoragePath is null)
            settings.StorageLocation = StorageLocation.UserDirectory;
        if (settings.StorageLocation == StorageLocation.ProgramDirectory && !Storage.ProgramConfigRootExists())
            settings.StorageLocation = StorageLocation.UserDirectory;
        settings.RecentConnectionPaths ??= new List<string>();
        settings.CollapsedFolderPaths ??= new List<string>();
        if (string.IsNullOrWhiteSpace(settings.LastSelectedConnectionPath))
            settings.LastSelectedConnectionPath = null;
        if (!IsValidWindowDimension(settings.MainWindowWidth))
            settings.MainWindowWidth = null;
        if (!IsValidWindowDimension(settings.MainWindowHeight))
            settings.MainWindowHeight = null;
        // Position is only meaningful as a pair.
        if (settings.MainWindowX is null || settings.MainWindowY is null)
        {
            settings.MainWindowX = null;
            settings.MainWindowY = null;
        }
        settings.TerminalTabMaxRows = Math.Clamp(settings.TerminalTabMaxRows, 1, 20);
        settings.ConnectionPanelWidth = double.IsFinite(settings.ConnectionPanelWidth)
            ? Math.Clamp(settings.ConnectionPanelWidth, 180, 600)
            : 306;
        settings.AiPanelWidth = double.IsFinite(settings.AiPanelWidth)
            ? Math.Clamp(settings.AiPanelWidth, 240, 1200)
            : 380;
        settings.FileBrowserPanelHeight = double.IsFinite(settings.FileBrowserPanelHeight)
            ? Math.Clamp(settings.FileBrowserPanelHeight, 120, 1600)
            : 260;
        settings.MonitorPanelWidth = double.IsFinite(settings.MonitorPanelWidth)
            ? Math.Clamp(settings.MonitorPanelWidth, 180, 600)
            : 260;
        if (string.IsNullOrWhiteSpace(settings.FileBrowserEditorPath))
            settings.FileBrowserEditorPath = null;
        if (string.IsNullOrWhiteSpace(settings.LastMcpProjectDirectory))
            settings.LastMcpProjectDirectory = null;
        settings.LastMcpWrittenTargetPaths = NormalizeMcpWrittenTargetPaths(settings.LastMcpWrittenTargetPaths);
        settings.LastMcpGlobalWrittenTargetIds = NormalizeMcpWrittenTargetPaths(settings.LastMcpGlobalWrittenTargetIds);
        if (!Enum.IsDefined(settings.AiRunMode) || settings.AiRunMode == AgentCliRunMode.Ide)
            settings.AiRunMode = AgentCliRunMode.Cli;
        // Terminal-only agents (OpenCode, Pi; stored under AiGrokRunMode for settings compatibility)
        // never persist Desktop or Ide here.
        if (!Enum.IsDefined(settings.AiGrokRunMode)
            || settings.AiGrokRunMode is AgentCliRunMode.Desktop or AgentCliRunMode.Ide)
            settings.AiGrokRunMode = AgentCliRunMode.Cli;
    }

    private static List<string> NormalizeMcpWrittenTargetPaths(List<string>? paths)
    {
        if (paths is null || paths.Count == 0)
            return new List<string>();

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void NormalizeRoamingSettings(RoamingAppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Language))
            settings.Language = null;
        if (string.IsNullOrWhiteSpace(settings.Theme))
            settings.Theme = null;
        if (settings.UpdateCheckIntervalHours < 0)
            settings.UpdateCheckIntervalHours = 0;
        settings.TerminalFontSize = Math.Clamp(settings.TerminalFontSize, 8, 36);
        settings.TerminalFontFamily = string.IsNullOrWhiteSpace(settings.TerminalFontFamily)
            ? null
            : settings.TerminalFontFamily.Trim();
        settings.TerminalColorScheme = TerminalAppearance.NormalizeSchemeName(settings.TerminalColorScheme);
        settings.TerminalScrollbackLines = TerminalAppearance.NormalizeScrollback(settings.TerminalScrollbackLines);
        if (string.IsNullOrWhiteSpace(settings.AiProvider))
            settings.AiProvider = null;

    }

    private static bool IsValidWindowDimension(double? value) =>
        value is { } number && double.IsFinite(number) && number > 0;


    /// <summary>
    /// True when the roaming settings file on disk holds exactly what this instance last
    /// saved or loaded — i.e. a watcher event for it was the app's own write. Compared by
    /// content rather than by time, so another instance's change is never mistaken for ours.
    /// </summary>
    public bool RoamingFileMatchesLastSave()
    {
        try
        {
            return JsonSettingsFile.TryLoad(
                       CurrentRoamingSettingsPath(),
                       RemoteManagerJsonContext.Default.RoamingAppSettings,
                       out var onDisk)
                   && string.Equals(
                       JsonSettingsFile.Serialize(onDisk, RemoteManagerJsonContext.Default.RoamingAppSettings),
                       _lastSavedRoamingJson,
                       StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private string CurrentRoamingSettingsPath() =>
        _roamingSettingsPathOverride
        ?? ResolveSettingsPath(CurrentStorageLocation, Settings.CustomStoragePath);

    /// <summary>Reloads the roaming settings file from the active storage Config folder.</summary>
    public void ReloadRoamingSettings()
    {
        NormalizeSettings(Settings);
        var machineSettings = ToMachineSettings(Settings);
        var path = CurrentRoamingSettingsPath();
        var roamingSettings = LoadRoamingSettings(path, ToRoamingSettings(Settings));
        NormalizeRoamingSettings(roamingSettings);

        Settings = MergeSettings(machineSettings, roamingSettings);
        NormalizeSettings(Settings);
        RoamingSettingsPath = CurrentRoamingSettingsPath();
        _lastSavedRoamingPath = RoamingSettingsPath;
        _baseRoamingSettings = JsonSettingsFile.Clone(
            ToRoamingSettings(Settings), RemoteManagerJsonContext.Default.RoamingAppSettings);
        _lastSavedRoamingJson = JsonSettingsFile.Serialize(
            _baseRoamingSettings, RemoteManagerJsonContext.Default.RoamingAppSettings);
    }

    /// <summary>Persists changed settings to their machine-local and roaming files.</summary>
    public bool SaveIfChanged()
    {
        NormalizeSettings(Settings);

        var localMachine = ToMachineSettings(Settings);
        var localRoaming = ToRoamingSettings(Settings);
        var machineJson = JsonSettingsFile.Serialize(localMachine, RemoteManagerJsonContext.Default.MachineAppSettings);
        var roamingPath = CurrentRoamingSettingsPath();
        var roamingJson = JsonSettingsFile.Serialize(localRoaming, RemoteManagerJsonContext.Default.RoamingAppSettings);

        var saved = true;
        var mergedMachine = localMachine;
        var mergedRoaming = localRoaming;

        if (!string.Equals(machineJson, _lastSavedMachineJson, StringComparison.Ordinal))
        {
            var machineSaved = JsonSettingsFile.TryMergeAndWrite<MachineAppSettings>(
                MachineSettingsPath, _baseMachineSettings, localMachine,
                NormalizeMachineSettings, forceAllLocal: false,
                RemoteManagerJsonContext.Default.MachineAppSettings, out mergedMachine);
            saved &= machineSaved;
            if (machineSaved)
            {
                // Clone: Settings is rebuilt from mergedMachine below and would
                // otherwise share its List instances with this baseline.
                _baseMachineSettings = JsonSettingsFile.Clone(
                    mergedMachine, RemoteManagerJsonContext.Default.MachineAppSettings);
                _lastSavedMachineJson = JsonSettingsFile.Serialize(
                    mergedMachine, RemoteManagerJsonContext.Default.MachineAppSettings);
            }
        }

        var roamingPathChanged = !string.Equals(
            roamingPath, _lastSavedRoamingPath, StringComparison.OrdinalIgnoreCase);
        if (roamingPathChanged || !string.Equals(roamingJson, _lastSavedRoamingJson, StringComparison.Ordinal))
        {
            var roamingSaved = JsonSettingsFile.TryMergeAndWrite<RoamingAppSettings>(
                roamingPath, _baseRoamingSettings, localRoaming,
                NormalizeRoamingSettings,
                forceAllLocal: roamingPathChanged && !File.Exists(roamingPath),
                RemoteManagerJsonContext.Default.RoamingAppSettings,
                out mergedRoaming);
            saved &= roamingSaved;
            if (roamingSaved)
            {
                RoamingSettingsPath = roamingPath;
                _lastSavedRoamingPath = roamingPath;
                // Clone, for the same reason the machine baseline is cloned: Settings is rebuilt
                // from mergedRoaming below, so an uncloned baseline would share its Dictionary
                // and List instances. The next save would then diff those collections against
                // themselves, see no change, and silently drop the edit.
                _baseRoamingSettings = JsonSettingsFile.Clone(
                    mergedRoaming, RemoteManagerJsonContext.Default.RoamingAppSettings);
                _lastSavedRoamingJson = JsonSettingsFile.Serialize(
                    mergedRoaming, RemoteManagerJsonContext.Default.RoamingAppSettings);
            }
        }

        if (saved)
        {
            Settings = MergeSettings(mergedMachine, mergedRoaming);
            NormalizeSettings(Settings);
        }
        return saved;
    }

    /// <summary>Resolves the active Config folder for roaming settings and user data.</summary>
    public string ResolveConfigRoot() =>
        ResolveConfigRoot(CurrentStorageLocation, Settings.CustomStoragePath);

    /// <summary>Resolves the connections root folder for the current setting.</summary>
    public string ResolveConnectionsRoot() =>
        ResolveConnectionsRoot(CurrentStorageLocation, Settings.CustomStoragePath);

    /// <summary>Resolves the script-suite root folder for the current setting.</summary>
    public string ResolveScriptsRoot() =>
        ResolveScriptsRoot(CurrentStorageLocation, Settings.CustomStoragePath);

    /// <summary>Resolves the app-bundled script-suite root folder.</summary>
    public static string ResolveBuiltInScriptsRoot() =>
        Path.Combine(Storage.ProgramDir, "Data", "Scripts");

    /// <summary>Resolves the Config folder for a given storage location.</summary>
    public static string ResolveConfigRoot(StorageLocation location, string? customPath = null) =>
        Storage.ResolveConfigRoot(location, customPath);

    /// <summary>Resolves settings.json under the Config folder for a given storage location.</summary>
    public static string ResolveSettingsPath(StorageLocation location, string? customPath = null) =>
        Storage.ResolveSettingsPath(location, customPath);

    /// <summary>Resolves the connections root folder for a given storage location.
    /// <paramref name="customPath"/> is the base directory used when
    /// <paramref name="location"/> is <see cref="StorageLocation.CustomDirectory"/>.</summary>
    public static string ResolveConnectionsRoot(StorageLocation location, string? customPath = null) =>
        Path.Combine(Storage.ResolveConfigRoot(location, customPath), "Connections");

    /// <summary>Resolves the script-suite root folder for a given storage location.
    /// <paramref name="customPath"/> is the base directory used when
    /// <paramref name="location"/> is <see cref="StorageLocation.CustomDirectory"/>.</summary>
    public static string ResolveScriptsRoot(StorageLocation location, string? customPath = null) =>
        Path.Combine(Storage.ResolveConfigRoot(location, customPath), "Scripts");

    /// <summary>
    /// Moves the whole roaming Config folder to a new root. Existing destination
    /// files with the same relative paths are replaced by the current Config.
    /// </summary>
    public static void MoveConfigRoot(string sourceRoot, string destRoot) =>
        SettingsStorage.MoveConfigRoot(sourceRoot, destRoot);
}
