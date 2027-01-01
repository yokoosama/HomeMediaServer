using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeMediaServer.Updater;
using Xunit;

namespace HomeMediaServer.Updater.Tests;

public sealed class ReleaseUpdaterTests : IDisposable
{
    private const string Repository = "example/media";
    private const string OldTag = "v1.0.0";
    private const string NewTag = "v1.1.0";
    private const string SampleCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string root = Directory.CreateTempSubdirectory("media-release-").FullName;

    [Fact]
    public void StartsDependenciesBeforeConsumersAndSkipsTheActiveWorkerAndSetup()
    {
        var services = JsonNode.Parse("""
            {
              "bazarr": {}, "worker-refresh": {}, "jellyseerr": {}, "jellyfin": {},
              "sonarr": {}, "byparr": {}, "updater": {},
              "dashboard": {}, "release-worker": {}, "setup": {"profiles":["setup"]}, "custom": {}
            }
            """)!.AsObject();

        Assert.Equal(new[]
        {
            "updater", "dashboard", "worker-refresh", "sonarr", "bazarr",
            "jellyfin", "jellyseerr", "byparr", "custom"
        }, ComposeDeployment.StartupOrder(services));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ComposeLayersAvailableEnvironmentFiles(bool hasDefaults, bool hasLocal)
    {
        List<string> expected = ["compose"];
        if (hasDefaults)
        {
            Write(".env.example", "DASHBOARD_PORT=8080");
            expected.AddRange(["--env-file", ".env.example"]);
        }
        if (hasLocal)
        {
            Write(".env", "DASHBOARD_PORT=18080");
            expected.AddRange(["--env-file", ".env"]);
        }
        expected.Add("config");

        var docker = new DockerCli(root, default);
        Assert.Equal(expected, docker.ComposeArguments(["config"]));
        Assert.Equal(new[] { "compose", "--env-file", "/dev/null", "-f", "rendered.yml", "config" },
            docker.WithModel("rendered.yml").ComposeArguments(["config"]));
    }

    [Theory]
    [InlineData("src/Dashboard")]
    [InlineData("dashboard")]
    public async Task InstallsTheFullComposeArchiveAndKeepsLocalData(string dashboardDirectory)
    {
        PrepareInstallation();
        var files = Files(dashboardDirectory);
        foreach (var directory in new[] { "src/", "src/Updater/", "src/Setup/", "src/Server/", "src/AppHost/",
            "config/", "config/jellyfin/", dashboardDirectory + "/", "media/", "media/movies/",
            ".media-server-update/", ".media-server-update/public/" })
        {
            files.Add(directory, "");
        }

        using var http = CreateHttp(MakeArchive(files));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        var applied = await worker.ApplyLatestAsync(new ReleaseClient(http), (path, _) =>
        {
            Assert.Equal(root, path);
            Assert.Equal(NewTag, ReleaseIdentity.Read(root)!.Tag);
            Assert.Equal("new compose", Read("docker-compose.yml"));
            Assert.Equal("new worker definition", Read("src/Updater/Dockerfile"));
            Assert.Equal("new dashboard", Read(dashboardDirectory + "/index.html.template"));
            Assert.Equal("new API", Read("src/Server/Dockerfile"));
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
    public async Task InstallsAnImageArchiveWithoutBuildSourcesAndKeepsLocalData()
    {
        PrepareInstallation();
        Write("release-files.json", """["src/Updater/Dockerfile","scripts/obsolete.py"]""");
        var files = Files();
        files.Remove("src/Updater/Dockerfile");
        files.Remove("src/Setup/Dockerfile");
        files.Remove("src/Server/Dockerfile");
        files.Add("src/Updater/refresh-worker.sh", "refresh script");
        using var http = CreateHttp(MakeArchive(files));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);

        var applied = await worker.ApplyLatestAsync(new ReleaseClient(http), (path, _) =>
        {
            Assert.Equal(root, path);
            Assert.Equal("refresh script", Read("src/Updater/refresh-worker.sh"));
            Assert.False(File.Exists(Path.Combine(root, "src/Updater/Dockerfile")));
            return Task.CompletedTask;
        });

        Assert.Equal(NewTag, applied);
        Assert.Contains(NewTag, Read(".media-server-update/public/version.json"));
        Assert.Equal("LOCAL_SECRET=keep", Read(".env"));
        Assert.Equal("custom preferences", Read("config/jellyfin/user.json"));
        Assert.Equal("library data", Read("media/movies/local.txt"));
    }

    [Fact]
    public async Task FailedImagePreparationLeavesTheInstallationIntact()
    {
        PrepareInstallation();
        using var http = CreateHttp(MakeArchive(Files()));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        var failure = new InvalidOperationException("Could not download the release images.");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.ApplyLatestAsync(new ReleaseClient(http),
                (_, _) => throw new Exception("Activation must not be called"),
                prepare: staging =>
                {
                    Assert.Equal("new compose", File.ReadAllText(Path.Combine(staging, "docker-compose.yml")));
                    Assert.Equal("old compose", Read("docker-compose.yml"));
                    Assert.False(new ReleaseTransaction(root).IsPending);
                    throw failure;
                }));

        Assert.Same(failure, error);
        Assert.Equal("old compose", Read("docker-compose.yml"));
        Assert.Equal("old file", Read("scripts/obsolete.py"));
        Assert.Equal(OldTag, ReleaseIdentity.Read(root)!.Tag);
        Assert.Contains(OldTag, Read(".media-server-update/public/version.json"));
        Assert.False(Directory.Exists(new ReleaseTransaction(root).Staging));
    }

    [Fact]
    public async Task RestoresThePreviousFilesWhenActivationFails()
    {
        PrepareInstallation();
        using var http = CreateHttp(MakeArchive(Files()));
        var worker = new ReleaseWorker(root, new DockerCli(root, default), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ApplyLatestAsync(new ReleaseClient(http), (_, _) =>
            throw new InvalidOperationException("Failed to start")));

        Assert.Equal(OldTag, ReleaseIdentity.Read(root)!.Tag);
        Assert.Equal("old compose", Read("docker-compose.yml"));
        Assert.Equal("old worker definition", Read("src/Updater/Dockerfile"));
        Assert.Equal("old file", Read("scripts/obsolete.py"));
        Assert.False(File.Exists(Path.Combine(root, "src/Server/Dockerfile")));
        Assert.Contains(OldTag, Read(".media-server-update/public/version.json"));
        Assert.Equal("LOCAL_SECRET=keep", Read(".env"));
    }

    [Fact]
    public async Task RejectsAnArchiveWithAnIncorrectDigestBeforeActivation()
    {
        PrepareInstallation();
        using var http = CreateHttp(MakeArchive(Files()), digest: new string('0', 64));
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
        var release = await new ReleaseClient(http).FindUpdateAsync(new ReleaseIdentity(Repository, NewTag, SampleCommit), default);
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

    [Fact]
    public void RejectsArchiveEntriesThatEscapeTheInstallation()
    {
        var path = Path.Combine(root, "archive");
        var data = new Dictionary<string, string>(Files()) { ["scripts/../../.env"] = "overwrite" };
        File.WriteAllBytes(path, MakeArchive(data));
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        Assert.Throws<InvalidOperationException>(() => ReleaseArchive.Extract(path, staging));
        Assert.False(File.Exists(Path.Combine(root, ".env")));
    }

    [Fact]
    public void RejectsZipSymlinks()
    {
        var path = Path.Combine(root, "archive");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            archive.CreateEntry("scripts/link").ExternalAttributes = unchecked((int)0xA1FF0000);
        }
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        Assert.Throws<InvalidOperationException>(() => ReleaseArchive.Extract(path, staging));
    }

    [Fact]
    public void UsesDaemonPathsForRelativeMounts()
    {
        Assert.Equal("/run/desktop/mnt/host/project/media/movies",
            ComposeDeployment.HostPath("/run/desktop/mnt/host/project", "./media/movies"));
        Assert.Throws<InvalidOperationException>(() => ComposeDeployment.HostPath("/install", "./../outside"));
    }

    [Fact]
    public void AnUpdateLeavesItsOwnWorkerRunning()
    {
        var model = System.Text.Json.Nodes.JsonNode.Parse("""{"services":{"dashboard":{},"updater":{},"release-worker":{}}}""")!.AsObject();
        ComposeDeployment.ExcludeRunningUpdater(model);
        Assert.Null(model["services"]!["release-worker"]);
        Assert.NotNull(model["services"]!["dashboard"]);
        Assert.NotNull(model["services"]!["updater"]);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private void PrepareInstallation()
    {
        Write(".env", "LOCAL_SECRET=keep");
        Write("docker-compose.yml", "old compose");
        Write("src/Updater/Dockerfile", "old worker definition");
        Write("release-version.json", Identity(OldTag));
        Write("release-files.json", "[\"scripts/obsolete.py\"]");
        Write("scripts/obsolete.py", "old file");
        Write("config/jellyfin/user.json", "custom preferences");
        Write("media/movies/local.txt", "library data");
        Write(".jellyfin-backups/example.zip", "backup");
        Write("local.txt", "local file");
        Write(".media-server-update/public/version.json", Identity(OldTag));
    }

    private static Dictionary<string, string> Files(string dashboardDirectory = "src/Dashboard") => new()
    {
        [".env.example"] = "example configuration",
        ["docker-compose.yml"] = "new compose",
        ["src/Updater/Dockerfile"] = "new worker definition",
        ["release-version.json"] = Identity(NewTag),
        [".media-server-update/public/version.json"] = Identity(NewTag),
        ["release-files.json"] = "[]",
        [dashboardDirectory + "/index.html.template"] = "new dashboard",
        [dashboardDirectory + "/default.conf"] = "new nginx config",
        ["config/jellyfin/user.json"] = "bundled preferences",
        ["src/Setup/Dockerfile"] = "new setup",
        ["src/Server/Dockerfile"] = "new API"
    };

    private static string Identity(string tag) => JsonSerializer.Serialize(new ReleaseIdentity(Repository, tag, SampleCommit));

    private void Write(string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(root, path));

    private static byte[] MakeArchive(Dictionary<string, string> files)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }
        return output.ToArray();
    }

    private static HttpClient CreateHttp(byte[] archive, string tag = NewTag, string? digest = null)
    {
        var file = $"HomeMediaServer-{tag}.zip";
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
