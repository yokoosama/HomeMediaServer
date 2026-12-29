using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeMediaServer.Launcher;
using Xunit;

namespace HomeMediaServer.Launcher.Tests;

public sealed class ReleaseUpdaterTests : IDisposable
{
    private const string Repository = "example/media";
    private const string OldTag = "v1.0.0";
    private const string NewTag = "v1.1.0";
    private const string SampleCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string root = Directory.CreateTempSubdirectory("media-release-").FullName;

    [Fact]
    public async Task InstallsTheFullPlatformArchiveAndKeepsLocalData()
    {
        PrepareInstallation();
        using var http = CreateHttp(CreatePlatformArchive(Files()));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        var applied = await worker.ApplyLatestAsync(new ReleaseClient(http), (path, _) =>
        {
            Assert.Equal(root, path);
            Assert.Equal(NewTag, ReleaseIdentity.Read(root)!.Tag);
            Assert.Equal("new compose", Read("docker-compose.yml"));
            Assert.Equal("new executable", Read(ReleaseClient.ExecutableName));
            Assert.Equal("new dashboard", Read("dashboard/index.html.template"));
            Assert.Equal("new API", Read("updater/request_server.py"));
            Assert.False(File.Exists(Path.Combine(root, "scripts/obsolete.py")));
            Assert.Contains(OldTag, Read(".media-server-update/public/version.json"));
            return Task.CompletedTask;
        });

        Assert.Equal(NewTag, applied);
        Assert.Contains(NewTag, Read(".media-server-update/public/version.json"));
        Assert.Equal("LOCAL_SECRET=keep", Read(".env"));
        Assert.Equal("custom preferences", Read("config/jellyfin/user.json"));
        Assert.Equal("library data", Read("media/movies/local.txt"));
        Assert.Equal("backup", Read(".jellyfin-backups/example.zip"));
        Assert.Equal("local file", Read("local.txt"));
        Assert.False(Directory.Exists(Path.Combine(root, ".media-server-release", "transaction")));
    }

    [Fact]
    public async Task RestoresThePreviousFilesWhenActivationFails()
    {
        PrepareInstallation();
        using var http = CreateHttp(CreatePlatformArchive(Files()));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ApplyLatestAsync(new ReleaseClient(http), (_, _) =>
            throw new InvalidOperationException("Failed to start")));

        Assert.Equal(OldTag, ReleaseIdentity.Read(root)!.Tag);
        Assert.Equal("old compose", Read("docker-compose.yml"));
        Assert.Equal("old executable", Read(ReleaseClient.ExecutableName));
        Assert.Equal("old file", Read("scripts/obsolete.py"));
        Assert.False(File.Exists(Path.Combine(root, "updater/request_server.py")));
        Assert.Contains(OldTag, Read(".media-server-update/public/version.json"));
        Assert.Equal("LOCAL_SECRET=keep", Read(".env"));
    }

    [Fact]
    public async Task RejectsAnArchiveWithAnIncorrectDigestBeforeActivation()
    {
        PrepareInstallation();
        using var http = CreateHttp(CreatePlatformArchive(Files()), digest: new string('0', 64));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.ApplyLatestAsync(new ReleaseClient(http), (_, _) => throw new Exception("Activation must not be called")));
        Assert.Contains("digest", error.Message);
        Assert.Equal("old compose", Read("docker-compose.yml"));
    }

    [Fact]
    public async Task SkipsAnOlderReleaseEvenIfGitHubMarksItLatest()
    {
        using var http = CreateHttp([], tag: OldTag);
        var release = await new ReleaseClient(http).FindUpdateAsync(new ReleaseIdentity(Repository, NewTag, SampleCommit),
            ReleaseClient.RuntimeId(), default);
        Assert.Null(release);
    }

    [Fact]
    public async Task ASecondLaunchRollsBackAnInterruptedFileReplacement()
    {
        PrepareInstallation();
        var transaction = new ReleaseTransaction(root);
        transaction.Begin();
        File.WriteAllText(Path.Combine(transaction.Staging, "docker-compose.yml"), "staged compose");
        await transaction.ApplyAsync(["docker-compose.yml"]);
        Assert.Equal("staged compose", Read("docker-compose.yml"));
        new ReleaseTransaction(root).Recover();
        Assert.Equal("old compose", Read("docker-compose.yml"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsArchiveEntriesThatEscapeTheInstallation(bool zip)
    {
        var path = Path.Combine(root, "archive");
        var data = new Dictionary<string, string>(Files()) { ["scripts/../../.env"] = "overwrite" };
        File.WriteAllBytes(path, MakeArchive(data, zip));
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        Assert.Throws<InvalidOperationException>(() => ReleaseArchive.Extract(path, staging, zip));
        Assert.False(File.Exists(Path.Combine(root, ".env")));
    }

    [Fact]
    public void RejectsTarSymlinks()
    {
        var path = Path.Combine(root, "archive");
        using (var stream = File.Create(path))
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
        using (var writer = new TarWriter(gzip))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "scripts/link") { LinkName = "../../.env" });
        }
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        Assert.Throws<InvalidOperationException>(() => ReleaseArchive.Extract(path, staging, zip: false));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private void PrepareInstallation()
    {
        Write(".env", "LOCAL_SECRET=keep");
        Write("docker-compose.yml", "old compose");
        Write(ReleaseClient.ExecutableName, "old executable");
        Write("release-version.json", Identity(OldTag));
        Write("release-files.json", "[\"scripts/obsolete.py\"]");
        Write("scripts/obsolete.py", "old file");
        Write("config/jellyfin/user.json", "custom preferences");
        Write("media/movies/local.txt", "library data");
        Write(".jellyfin-backups/example.zip", "backup");
        Write("local.txt", "local file");
        Write(".media-server-update/public/version.json", Identity(OldTag));
    }

    private static Dictionary<string, string> Files() => new()
    {
        [".env.example"] = "example configuration",
        ["docker-compose.yml"] = "new compose",
        [ReleaseClient.ExecutableName] = "new executable",
        ["release-version.json"] = Identity(NewTag),
        ["release-files.json"] = "[]",
        ["dashboard/index.html.template"] = "new dashboard",
        ["dashboard/default.conf"] = "new nginx config",
        ["config/jellyfin/user.json"] = "bundled preferences",
        ["scripts/setup.py"] = "new setup",
        ["updater/request_server.py"] = "new API"
    };

    private static string Identity(string tag) => JsonSerializer.Serialize(new ReleaseIdentity(Repository, tag, SampleCommit));

    private void Write(string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(root, path));

    private static byte[] CreatePlatformArchive(Dictionary<string, string> files) => MakeArchive(files, OperatingSystem.IsWindows());

    private static byte[] MakeArchive(Dictionary<string, string> files, bool zip)
    {
        using var output = new MemoryStream();
        if (zip)
        {
            using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }
        else
        {
            using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
            using var writer = new TarWriter(gzip);
            foreach (var (path, text) in files)
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./" + path) { DataStream = data });
            }
        }
        return output.ToArray();
    }

    private static HttpClient CreateHttp(byte[] archive, string tag = NewTag, string? digest = null)
    {
        var runtime = ReleaseClient.RuntimeId();
        var extension = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        var file = $"HomeMediaServer-{tag}-{runtime}.{extension}";
        var api = $"https://api.github.com/repos/{Repository}/releases/latest";
        var download = $"https://github.com/{Repository}/releases/download/{tag}/{file}";
        var response = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft = false,
            prerelease = false,
            assets = new[]
            {
                new
                {
                    name = file,
                    state = "uploaded",
                    size = archive.Length,
                    digest = "sha256:" + (digest ?? Convert.ToHexString(SHA256.HashData(archive))),
                    browser_download_url = download
                }
            }
        });

        return new HttpClient(new TestHandler((request, _) => request.RequestUri!.AbsoluteUri switch
        {
            var url when url == api => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) },
            var url when url == download => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }));
    }

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request, token));
    }
}
