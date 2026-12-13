using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekRemoteManager.Services;
using JeekRemoteManager.ViewModels;
using JeekTools.Update;

namespace JeekRemoteManager.Tests;

public class AutoUpdaterTests
{
    [Theory]
    [InlineData("JeekRemoteManager.exe", true)]
    [InlineData("Data/Scripts/Demo/run.sh", true)]
    [InlineData("Data/Languages.tab", true)]
    [InlineData("Config/settings.json", false)]
    [InlineData("Connections/prod.json", false)]
    [InlineData("Scripts/custom.sh", false)]
    [InlineData("Logs/app.log", false)]
    public void Payload_filter_preserves_root_user_folders_and_allows_bundled_data_scripts(string rel, bool expected) =>
        Assert.Equal(expected, AutoUpdateService.IsUpdatePayloadFile(rel));

    [Fact]
    public async Task Probe_keeps_a_useful_partial_sample_at_its_deadline_and_uses_normal_get()
    {
        bool? usedRange = null;
        using var handler = new Handler(request =>
        {
            usedRange = request.Headers.Range is not null;
            return Response(new ChunkStream(new byte[300 * 1024], 64 * 1024, holdAtEnd: true, delayMilliseconds: 0));
        });
        var source = new UpdateSource("CNB", "https://unit.test/latest.json", "https://unit.test/package.zip");
        var selector = new SourceSpeedSelector(
            () => new HttpClient(handler, false),
            userAgent: "Test/1.0",
            probeTimeout: TimeSpan.FromMilliseconds(500),
            probeBytes: 2 * 1024 * 1024,
            minUsefulBytes: 32 * 1024);
        var results = await selector.ProbeAllAsync([source]);

        var result = Assert.Single(results);
        Assert.False(usedRange);
        Assert.True(result.Ok);
        Assert.True(result.TimedOut);
        Assert.Equal(300 * 1024, result.Bytes);
        Assert.True(result.BytesPerSecond > 0);
    }

    [Fact]
    public async Task Probe_rejects_an_insufficient_partial_sample()
    {
        using var handler = new Handler(_ =>
            Response(new ChunkStream(new byte[16 * 1024], 16 * 1024, holdAtEnd: true, delayMilliseconds: 0)));
        var source = new UpdateSource("CNB", "https://unit.test/latest.json", "https://unit.test/package.zip");
        var selector = new SourceSpeedSelector(
            () => new HttpClient(handler, false),
            userAgent: "Test/1.0",
            probeTimeout: TimeSpan.FromMilliseconds(250),
            probeBytes: 2 * 1024 * 1024,
            minUsefulBytes: 32 * 1024);
        var results = await selector.ProbeAllAsync([source]);

        var result = Assert.Single(results);
        Assert.False(result.Ok);
        Assert.True(result.TimedOut);
        Assert.Equal(16 * 1024, result.Bytes);
    }

    [Fact]
    public async Task Postponed_update_reuses_the_staged_executable_and_confirms_once_per_attempt()
    {
        using var root = new TestDirectory();
        using var fixture = new DownloadFixture();
        var updates = new AutoUpdateService(fixture.CreateClient());
        var settings = new SettingsService(Path.Combine(root.Path, "machine.json"), Path.Combine(root.Path, "roaming.json"));
        settings.Settings.StorageLocation = StorageLocation.CustomDirectory;
        settings.Settings.CustomStoragePath = root.Path;
        var vm = new MainWindowViewModel(new ConnectionStore(settings.ResolveConnectionsRoot()), new ConnectionLauncher(), settings);
        var events = new List<string>();
        var accept = false;
        vm.ConfirmAsync = (title, message) =>
        {
            Assert.NotNull(updates.TryGetReusableStagedExePath());
            Assert.Equal(Localizer.Get("DialogUpdateReadyTitle"), title);
            Assert.Equal(string.Format(Localizer.Get("DialogUpdateReadyMessage"), AutoUpdateService.LocalCommitCount, 1000), message);
            events.Add("confirm");
            return Task.FromResult(accept);
        };
        bool Launch(string path)
        {
            events.Add(path);
            return true;
        }

        try
        {
            await vm.PromptUpdateAsync(false, await updates.HasUpdateAsync(allowDevCheck: true), updates, Launch);
            Assert.Equal(["confirm"], events);
            Assert.Equal(Localizer.Get("StatusUpdatePostponed"), vm.StatusMessage);
            var staged = Assert.IsType<string>(updates.TryGetReusableStagedExePath());
            var requests = fixture.PackageRequests;
            Assert.True(requests > 0);

            accept = true;
            await vm.PromptUpdateAsync(true, await updates.HasUpdateAsync(allowDevCheck: true), updates, Launch);
            Assert.Equal(["confirm", "confirm", staged], events);
            Assert.Equal(requests, fixture.PackageRequests);

            fixture.Version++;
            Assert.Equal(UpdateCheckOutcome.Available, await updates.HasUpdateAsync(allowDevCheck: true));
            Assert.Null(updates.TryGetReusableStagedExePath());
            fixture.Version--;
            Assert.Equal(UpdateCheckOutcome.Available, await updates.HasUpdateAsync(allowDevCheck: true));
            Assert.Equal(staged, updates.TryGetReusableStagedExePath());
            File.Delete(staged);
            Assert.Null(updates.TryGetReusableStagedExePath());
        }
        finally
        {
            vm.Detach();
        }
    }

    [Fact]
    public void Update_staging_and_self_replacement_use_the_expected_entry_points()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JeekRemoteManager", "Update"), AutoUpdateService.UpdateRoot);
        Assert.False(SelfUpdateApplier.TryHandleApplyUpdate(["--apply-update"], out _));
        using var root = new TestDirectory();
        Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            SelfUpdateApplier.LaunchApplyUpdate(Path.Combine(root.Path, "missing.exe"), root.Path));
    }

    [Fact]
    public async Task AppUpdateClient_fetches_manifest_verifies_sha256_and_stages_executable()
    {
        using var fixture = new DownloadFixture();
        var client = fixture.CreateClient();
        var check = await client.CheckAsync(allowDevCheck: true);
        Assert.NotNull(check);
        Assert.Equal(1000, check.Manifest.Version);

        var (stagedExe, winner) = await client.DownloadAndStageAsync(check);
        Assert.True(File.Exists(stagedExe));
        Assert.Equal("TestApp.exe", Path.GetFileName(stagedExe));
        Assert.Equal(fixture.Payload, await File.ReadAllBytesAsync(stagedExe));
        Assert.Equal("GitHub", winner.Name);
    }

    [Fact]
    public async Task Http_failures_throw_across_all_sources()
    {
        using var fixture = new DownloadFixture(httpFailures: true);
        var client = fixture.CreateClient();
        var check = await client.CheckAsync(allowDevCheck: true);
        Assert.NotNull(check);

        await Assert.ThrowsAsync<IOException>(() => client.DownloadAndStageAsync(check));
    }

    [Fact]
    public void ApplyUpdate_cleans_obsolete_managed_runtime_artifacts_while_preserving_user_data_and_new_payload()
    {
        var root = Path.Combine(Path.GetTempPath(), "JrmApplyCleanupTests", Guid.NewGuid().ToString("N"));
        var stage = Path.Combine(root, "stage");
        var target = Path.Combine(root, "target");
        try
        {
            // Simulated old non-AOT installation layout
            Directory.CreateDirectory(Path.Combine(target, "Runtime"));
            Directory.CreateDirectory(Path.Combine(target, "lib"));
            Directory.CreateDirectory(Path.Combine(target, "runtimes", "win-x64", "native"));
            Directory.CreateDirectory(Path.Combine(target, "Config"));
            Directory.CreateDirectory(Path.Combine(target, "Scripts"));
            Directory.CreateDirectory(Path.Combine(target, "ja"));
            Directory.CreateDirectory(Path.Combine(target, "zh-CN"));

            File.WriteAllText(Path.Combine(target, "JeekRemoteManager.exe"), "old-exe");
            File.WriteAllText(Path.Combine(target, "JeekRemoteManager.dll"), "old-managed");
            File.WriteAllText(Path.Combine(target, "JeekRemoteManager.deps.json"), "{}");
            File.WriteAllText(Path.Combine(target, "JeekRemoteManager.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(target, "Avalonia.Base.dll"), "old-avalonia");
            File.WriteAllText(Path.Combine(target, "libSkiaSharp.dll"), "old-skia");
            File.WriteAllText(Path.Combine(target, "AutoUpdate.ps1"), "# old updater");
            File.WriteAllText(Path.Combine(target, "version.txt"), "509");
            File.WriteAllText(Path.Combine(target, "user-notes.txt"), "keep-me");
            File.WriteAllText(Path.Combine(target, "Runtime", "App.dll"), "nested");
            File.WriteAllText(Path.Combine(target, "lib", "Old.dll"), "netbeauty");
            File.WriteAllText(Path.Combine(target, "runtimes", "win-x64", "native", "old.dll"), "rid");
            File.WriteAllText(Path.Combine(target, "Config", "settings.json"), "keep-config");
            File.WriteAllText(Path.Combine(target, "Scripts", "AutoUpdate.ps1"), "keep-user-script");
            File.WriteAllText(Path.Combine(target, "ja", "Old.resources.dll"), "old-sat");
            File.WriteAllText(Path.Combine(target, "zh-CN", "App.resources.dll"), "old-zh");
            File.WriteAllText(Path.Combine(target, "zh-CN", "Stale.resources.dll"), "stale-zh");

            // Simulated new Native AOT payload
            Directory.CreateDirectory(Path.Combine(stage, "zh-CN"));
            File.WriteAllText(Path.Combine(stage, "JeekRemoteManager.exe"), "new-aot-exe");
            File.WriteAllText(Path.Combine(stage, "libSkiaSharp.dll"), "new-skia");
            File.WriteAllText(Path.Combine(stage, "zh-CN", "App.resources.dll"), "new-zh");

            var exitCode = SelfUpdateApplier.ApplyUpdate(
                stage,
                target,
                waitProcessId: null,
                isPayloadFile: AutoUpdateService.IsUpdatePayloadFile,
                targetExeName: "JeekRemoteManager.exe",
                launchUpdatedExe: false);

            Assert.Equal(0, exitCode);
            Assert.Equal("new-aot-exe", File.ReadAllText(Path.Combine(target, "JeekRemoteManager.exe")));
            Assert.Equal("new-skia", File.ReadAllText(Path.Combine(target, "libSkiaSharp.dll")));
            Assert.Equal("new-zh", File.ReadAllText(Path.Combine(target, "zh-CN", "App.resources.dll")));

            // Obsolete managed runtime artifacts removed
            Assert.False(Directory.Exists(Path.Combine(target, "Runtime")));
            Assert.False(Directory.Exists(Path.Combine(target, "lib")));
            Assert.False(Directory.Exists(Path.Combine(target, "runtimes")));
            Assert.False(Directory.Exists(Path.Combine(target, "ja")));
            Assert.False(File.Exists(Path.Combine(target, "JeekRemoteManager.dll")));
            Assert.False(File.Exists(Path.Combine(target, "JeekRemoteManager.deps.json")));
            Assert.False(File.Exists(Path.Combine(target, "JeekRemoteManager.runtimeconfig.json")));
            Assert.False(File.Exists(Path.Combine(target, "Avalonia.Base.dll")));
            Assert.False(File.Exists(Path.Combine(target, "AutoUpdate.ps1")));
            Assert.False(File.Exists(Path.Combine(target, "version.txt")));
            Assert.False(File.Exists(Path.Combine(target, "zh-CN", "Stale.resources.dll")));

            // User data, preserved folders, and non-artifact user files kept intact
            Assert.Equal("keep-config", File.ReadAllText(Path.Combine(target, "Config", "settings.json")));
            Assert.Equal("keep-user-script", File.ReadAllText(Path.Combine(target, "Scripts", "AutoUpdate.ps1")));
            Assert.Equal("keep-me", File.ReadAllText(Path.Combine(target, "user-notes.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ApplyUpdate_removes_legacy_scripts_autoupdate_when_not_preserved()
    {
        var root = Path.Combine(Path.GetTempPath(), "JrmApplyScriptsTests", Guid.NewGuid().ToString("N"));
        var stage = Path.Combine(root, "stage");
        var target = Path.Combine(root, "target");
        try
        {
            Directory.CreateDirectory(Path.Combine(target, "Scripts"));
            File.WriteAllText(Path.Combine(target, "Scripts", "AutoUpdate.ps1"), "# legacy launcher updater");
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "JeekLauncher.exe"), "new-aot");

            var exitCode = SelfUpdateApplier.ApplyUpdate(
                stage,
                target,
                waitProcessId: null,
                isPayloadFile: SelfUpdateApplier.IsDefaultPayloadFile,
                targetExeName: "JeekLauncher.exe",
                launchUpdatedExe: false);

            Assert.Equal(0, exitCode);
            Assert.False(File.Exists(Path.Combine(target, "Scripts", "AutoUpdate.ps1")));
            Assert.False(Directory.Exists(Path.Combine(target, "Scripts")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class DownloadFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "JrmUpdaterTests", Guid.NewGuid().ToString("N"));
        private readonly Handler _handler;
        private int _packageRequests;
        public int PackageRequests => Volatile.Read(ref _packageRequests);
        public int Version { get; set; } = 1000;
        public byte[] Payload { get; } = Encoding.UTF8.GetBytes("test-binary-payload-1234567890");

        public DownloadFixture(bool httpFailures = false)
        {
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("TestApp.exe", CompressionLevel.NoCompression).Open())
                entry.Write(Payload);
            var package = archive.ToArray();
            var sha = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
            string ManifestJson() => $"{{\"version\":{Version},\"displayVersion\":\"v{Version}\",\"tag\":\"latest\",\"file\":\"TestApp.zip\",\"size\":{package.Length},\"sha256\":\"{sha}\",\"notes\":\"test\"}}";

            _handler = new Handler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("latest.json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ManifestJson()) };
                Interlocked.Increment(ref _packageRequests);
                if (httpFailures || request.RequestUri.Host == "cnb.test")
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return Response(new ChunkStream(package, 4096, delayMilliseconds: 1));
            });
        }

        public AppUpdateClient CreateClient() => new(new UpdateOptions
        {
            Sources =
            [
                new UpdateSource("CNB", "https://cnb.test/latest.json", "https://cnb.test/TestApp.zip"),
                new UpdateSource("GitHub", "https://gh.test/latest.json", "https://gh.test/TestApp.zip"),
            ],
            AppExeName = "TestApp.exe",
            StagingRoot = Path.Combine(_root, "stage"),
            PreferredSourceCachePath = Path.Combine(_root, "source.json"),
            CurrentVersion = 10,
            ProbeTimeout = TimeSpan.FromMilliseconds(200),
        }, () => new HttpClient(_handler, false));

        public void Dispose()
        {
            _handler.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }

    private static HttpResponseMessage Response(Stream body) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(body),
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private sealed class ChunkStream(byte[] data, int chunkSize, bool holdAtEnd = false, int delayMilliseconds = 1)
        : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (holdAtEnd && Position == Length)
                await Task.Delay(Timeout.Infinite, token);
            if (delayMilliseconds > 0)
                await Task.Delay(delayMilliseconds, token);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], token);
        }
    }
}
