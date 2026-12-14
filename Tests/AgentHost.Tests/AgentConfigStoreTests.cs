using JeekTools.Agents;
using JeekTools.Agents.Windows;

namespace AgentHost.Tests;

public class AgentConfigStoreTests
{
    private sealed class MemoryStore : IAgentConfigStore
    {
        private AgentRegistryConfig _config = new();
        public AgentRegistryConfig Load() => _config;
        public void Save(AgentRegistryConfig overrides) => _config = overrides;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StandaloneHostCanChooseStorage(bool file)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            IAgentConfigStore store = file
                ? new JsonFileAgentConfigStore(Path.Combine(root.FullName, "Agents.json")) : new MemoryStore();
            store.Save(new()
            {
                Providers = [new("demo", Surfaces: [new("terminal", Probe: new(Executables: ["demo.exe"]))])],
                GlobalTargets = [new("demo", Path: "%APPDATA%/demo.json")]
            });
            var runtime = WindowsAgents.Create(new IsolatedProbe { Paths = [@"C:\Path\demo.exe"] }, store: store);
            Assert.Equal(11, runtime.Catalog.Providers.Count());
            Assert.Equal(14, runtime.Targets.Globals.Count);
            var plan = await runtime.PlanAsync(new("demo", AgentLaunchMode.ExternalTerminal, root.FullName));
            Assert.Equal(@"C:\Path\demo.exe", plan?.Command?.FileName);
            Assert.Single(store.Load().Providers);
        }
        finally { root.Delete(true); }
    }
}
