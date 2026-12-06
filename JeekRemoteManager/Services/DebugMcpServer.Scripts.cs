using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using JeekRemoteManager.Models;

namespace JeekRemoteManager.Services;

internal static partial class DebugMcpServer
{
    private static Task<JsonObject> BuiltInScriptsSnapshotAsync()
    {
        // The isolated empty user root prevents user overrides from hiding bundled suites.
        var userRoot = Path.Combine(Path.GetTempPath(), "jrm-script-snapshot-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RemoteScriptStore(userRoot);
            var suites = new JsonArray();
            foreach (var suite in store.LoadAll().Where(s => s.Source == RemoteScriptSuiteSource.BuiltIn))
            {
                var parameters = new JsonArray();
                foreach (var p in suite.Parameters)
                {
                    parameters.Add((JsonNode)new JsonObject
                    {
                        ["name"] = p.Name,
                        ["type"] = p.Type.ToString(),
                    });
                }

                var scripts = new JsonArray();
                foreach (var script in suite.Scripts)
                    scripts.Add((JsonNode)JsonValue.Create(script.Name)!);

                var errors = new JsonArray();
                foreach (var err in suite.Errors)
                    errors.Add((JsonNode)JsonValue.Create(err)!);

                suites.Add((JsonNode)new JsonObject
                {
                    ["name"] = suite.Name,
                    ["relativePath"] = suite.RelativePath,
                    ["parameters"] = parameters,
                    ["scripts"] = scripts,
                    ["errors"] = errors,
                });
            }

            var root = new JsonObject { ["suites"] = suites };
            return Task.FromResult(ToolText(root.ToJsonString(PrettyOptions)));
        }
        finally
        {
            if (Directory.Exists(userRoot))
                Directory.Delete(userRoot);
        }
    }
}
