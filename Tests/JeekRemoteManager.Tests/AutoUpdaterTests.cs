using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using JeekRemoteManager.Services;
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

    private sealed class DownloadFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "JrmUpdaterTests", Guid.NewGuid().ToString("N"));
        private readonly Handler _handler;
        public byte[] Payload { get; } = Encoding.UTF8.GetBytes("test-binary-payload-1234567890");

        public DownloadFixture(bool httpFailures = false)
        {
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("TestApp.exe", CompressionLevel.NoCompression).Open())
                entry.Write(Payload);
            var package = archive.ToArray();
            var sha = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
            var manifestJson = $"{{\"version\":1000,\"displayVersion\":\"v1000\",\"tag\":\"latest\",\"file\":\"TestApp.zip\",\"size\":{package.Length},\"sha256\":\"{sha}\",\"notes\":\"test\"}}";

            _handler = new Handler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("latest.json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson) };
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
