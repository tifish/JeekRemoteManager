using System.Text.Json.Nodes;
using JeekTools.Mcp;

namespace JeekRemoteManager.Services;

internal static class JrmMcpIdentity
{
    public static McpApplicationIdentity App { get; } = new("JeekRemoteManager", "JeekRemoteManager", "jeek-remote-manager");
    public static McpAdapterInstaller Installer { get; } = new(App);

    public static McpAdapterOptions CreateOptions(string[] args)
    {
        string? connection = null;
        string? session = null;
        var options = McpAdapterOptions.Parse(args, App, DebugMcpContract.BuildUnifiedToolList, (option, value) =>
        {
            switch (option)
            {
                case "--connection": connection = value; return true;
                case "--session": session = value; return true;
                default: return false;
            }
        });

        return options with { ApplyDefaultArguments = ApplyDefaultArguments };

        // Fills in the connection and (for duplicated tabs) session this adapter was pinned to, so a
        // workspace or linked project does not have to name them on every call. Explicit arguments win:
        // if the caller already passed 'session' or 'connection', do not inject the default session.
        void ApplyDefaultArguments(JsonObject call)
        {
            var hasConnection = connection is { Length: > 0 };
            var hasSession = session is { Length: > 0 };
            if (!hasConnection && !hasSession)
                return;
            if (call["params"] is not JsonObject parameters)
                return;

            if (parameters["arguments"] is not JsonObject toolArgs)
            {
                toolArgs = [];
                parameters["arguments"] = toolArgs;
            }

            var callerProvidedTarget = toolArgs["session"] is not null || toolArgs["connection"] is not null;
            if (hasSession && !callerProvidedTarget)
                toolArgs["session"] = session;
            if (hasConnection && toolArgs["connection"] is null)
                toolArgs["connection"] = connection;
        }
    }
}
