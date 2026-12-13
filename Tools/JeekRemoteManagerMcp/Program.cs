using System.Runtime.Versioning;
using JeekRemoteManager.Services;
using JeekTools.Mcp;

[assembly: SupportedOSPlatform("windows")]

await McpStdioAdapter.RunAsync(JrmMcpIdentity.CreateOptions(args));
