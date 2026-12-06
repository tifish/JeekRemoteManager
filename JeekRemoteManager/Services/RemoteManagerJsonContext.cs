using System.Collections.Generic;
using System.Text.Json.Serialization;
using JeekRemoteManager.Models;

namespace JeekRemoteManager.Services;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(MachineAppSettings))]
[JsonSerializable(typeof(RoamingAppSettings))]
[JsonSerializable(typeof(Connection))]
[JsonSerializable(typeof(BastionLoginProfileStore.TemplateFile))]
[JsonSerializable(typeof(FinalShellImporter.FinalShellConnection))]
[JsonSerializable(typeof(FinalShellImporter.FinalShellFolder))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SshMfaProfileStore.Profile))]
[JsonSerializable(typeof(List<ConnectionScriptParameterValue>))]
internal partial class RemoteManagerJsonContext : JsonSerializerContext;
