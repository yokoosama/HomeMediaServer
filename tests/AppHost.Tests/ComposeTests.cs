using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace HomeMediaServer.AppHost.Tests;

public sealed class ComposeTests(PublishedCompose compose) : IClassFixture<PublishedCompose>
{
    [Fact]
    public async Task PublishedComposePreservesTheExistingInstallation()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: false, allProfiles: true);
        Assert.Equal("media-stack", model["name"]!.GetValue<string>());

        string[] persistentServices = ["jellyfin", "jellyseerr", "prowlarr", "qbittorrent", "radarr", "sonarr"];
        foreach (var service in persistentServices)
        {
            var volume = service + "-config";
            Assert.Equal("media-stack_" + volume, model["volumes"]![volume]!["name"]!.GetValue<string>());
        }

        var defaults = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: false, allProfiles: false);
        var byparr = Assert.IsType<JsonObject>(defaults["services"]!["byparr"]);
        Assert.Null(byparr["profiles"]);
        var healthcheck = Assert.IsType<JsonObject>(byparr["healthcheck"]);
        Assert.Equal("5s", healthcheck["interval"]!.GetValue<string>());
        Assert.Equal("1m30s", healthcheck["start_period"]!.GetValue<string>());
        Assert.Contains("http://127.0.0.1:8191/health", healthcheck["test"]!.AsArray()
            .Select(argument => argument!.GetValue<string>()));
        Assert.Null(defaults["services"]!["setup"]);
        Assert.Equal("setup", Assert.Single(model["services"]!["setup"]!["profiles"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task BazarrStartsByDefaultAndSharesTheArrMediaPath()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: true, allProfiles: false);
        var services = model["services"]!;
        var bazarr = Assert.IsType<JsonObject>(services["bazarr"]);
        Assert.Null(bazarr["profiles"]);
        var mounts = bazarr["volumes"]!.AsArray();
        Assert.Equal("sonarr", Assert.Single(bazarr["volumes_from"]!.AsArray())!.GetValue<string>());
        Assert.Equal("service_healthy", bazarr["depends_on"]!["sonarr"]!["condition"]!.GetValue<string>());
        Assert.Contains("http://127.0.0.1:8989/ping", services["sonarr"]!["healthcheck"]!["test"]!.AsArray()
            .Select(argument => argument!.GetValue<string>()));
        Assert.Equal("service_healthy", services["jellyseerr"]!["depends_on"]!["jellyfin"]!["condition"]!.GetValue<string>());
        Assert.Equal("3m0s", services["jellyseerr"]!["healthcheck"]!["start_period"]!.GetValue<string>());
        var bazarrConfig = Assert.Single(mounts)!;
        Assert.Equal("/config", bazarrConfig["target"]!.GetValue<string>());
        Assert.Equal("bazarr-config", bazarrConfig["source"]!.GetValue<string>());
        var sonarrLibrary = Assert.Single(services["sonarr"]!["volumes"]!.AsArray(),
            mount => mount!["target"]!.GetValue<string>() == "/data")!;
        Assert.Equal("E:/Home Media/Test Library", sonarrLibrary["source"]!.GetValue<string>());
        Assert.False(sonarrLibrary["read_only"]?.GetValue<bool>() ?? false);
        Assert.Equal("media-stack_bazarr-config", model["volumes"]!["bazarr-config"]!["name"]!.GetValue<string>());

        var port = Assert.Single(bazarr["ports"]!.AsArray())!;
        Assert.Equal("127.0.0.1", port["host_ip"]!.GetValue<string>());
        Assert.Equal("16767", port["published"]!.GetValue<string>());
        Assert.Equal("16767", services["dashboard"]!["environment"]!["BAZARR_PORT"]!.GetValue<string>());

        var withSetup = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: true, allProfiles: true);
        var setup = withSetup["services"]!["setup"]!;
        Assert.NotNull(setup["depends_on"]!["bazarr"]);
        var config = Assert.Single(setup["volumes"]!.AsArray(),
            mount => mount!["target"]!.GetValue<string>() == "/configs/bazarr")!;
        Assert.Equal("bazarr-config", config["source"]!.GetValue<string>());
        Assert.True(config["read_only"]!.GetValue<bool>());
    }

    [Fact]
    public async Task PlainComposeUpIncludesTheUpdaterAndOnlyTheWorkerGetsTheDockerSocket()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: false, allProfiles: false);
        var services = model["services"]!.AsObject();
        Assert.NotNull(services["updater"]);
        var worker = services["release-worker"]!;
        Assert.NotNull(worker["build"]);
        Assert.Null(worker["profiles"]);
        var socketUsers = services.Where(service => service.Value?["volumes"] is JsonArray mounts &&
            mounts.Any(mount => mount?["target"]?.GetValue<string>() == "/var/run/docker.sock"));
        Assert.Equal("release-worker", Assert.Single(socketUsers).Key);
        Assert.Contains(worker["volumes"]!.AsArray(), mount => mount?["target"]?.GetValue<string>() == "/installation");
    }

    [Fact]
    public async Task RootComposePublishesGrafanaAlongsideTheDashboard()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: true, allProfiles: true);
        var services = model["services"]!;
        Assert.NotNull(services["release-worker"]);
        Assert.Null(services["loki"]!["ports"]);
        Assert.Null(services["alloy"]!["ports"]);
        Assert.Equal("service_started", services["alloy"]!["depends_on"]!["loki"]!["condition"]!.GetValue<string>());
        var updaterNetworks = services["updater"]!["networks"]!.AsObject();
        Assert.True(updaterNetworks.ContainsKey("default"));
        Assert.True(updaterNetworks.ContainsKey("logs"));
        var grafana = services["grafana"]!;
        Assert.True(grafana["networks"]!.AsObject().ContainsKey("logs"));
        Assert.Equal("media-stack_grafana-data", model["volumes"]!["grafana-data"]!["name"]!.GetValue<string>());
        Assert.Contains(grafana["configs"]!.AsArray(), config =>
            config?["source"]?.GetValue<string>() == "grafana-service-logs" &&
            config["target"]?.GetValue<string>() == "/etc/grafana/dashboards/service-logs.json");
        var grafanaPort = Assert.Single(grafana["ports"]!.AsArray())!;
        Assert.Equal("192.0.2.10", grafanaPort["host_ip"]!.GetValue<string>());
        Assert.Equal("13000", grafanaPort["published"]!.GetValue<string>());
        Assert.Equal("13000", services["dashboard"]!["environment"]!["GRAFANA_PORT"]!.GetValue<string>());

        var defaults = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: false, allProfiles: false);
        var defaultGrafanaPort = Assert.Single(defaults["services"]!["grafana"]!["ports"]!.AsArray())!;
        Assert.Equal("127.0.0.1", defaultGrafanaPort["host_ip"]!.GetValue<string>());
        foreach (var service in new[] { "setup", "alloy" })
        {
            Assert.Contains(services[service]!["volumes"]!.AsArray(),
                mount => mount!["source"]!.GetValue<string>() == "setup-logs");
        }
    }

    [Fact]
    public async Task RootComposeCanBeRenderedByTheV132Worker()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: false,
            allProfiles: true, noPathResolution: true);
        var services = model["services"]!;
        Assert.Equal("./src/Setup", services["setup"]!["build"]!["context"]!.GetValue<string>());
        Assert.Equal("./src/Server", services["updater"]!["build"]!["context"]!.GetValue<string>());
        var qbittorrent = services["qbittorrent"]!;
        Assert.Contains(qbittorrent["volumes"]!.AsArray(), mount =>
            mount?["source"]?.GetValue<string>() == "./src/QBittorrent/enable-vuetorrent.sh" &&
            mount["target"]?.GetValue<string>() == "/hms-vuetorrent.sh" &&
            mount["read_only"]?.GetValue<bool>() == true);
        Assert.Equal("./", Assert.Single(services["worker-refresh"]!["volumes"]!.AsArray())!["source"]!.GetValue<string>());
        foreach (var service in new[] { "grafana", "loki", "alloy" })
        {
            Assert.DoesNotContain(services[service]!["volumes"]!.AsArray(),
                mount => mount!["type"]!.GetValue<string>() == "bind");
        }
        Assert.Equal("/var/run/docker.sock", model["configs"]!["docker-api-socket"]!["file"]!.GetValue<string>());
    }

    [Fact]
    public async Task AbsoluteMediaRootUsesOnlyExternalMountTargetsPresentInV140()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: true, allProfiles: true,
            noPathResolution: true);
        var services = model["services"]!.AsObject();
        var legacyTargets = new Dictionary<string, string[]>
        {
            ["jellyfin"] = ["/library/anime", "/library/movies", "/library/tvshows"],
            ["qbittorrent"] = ["/data/torrents"],
            ["radarr"] = ["/data"],
            ["sonarr"] = ["/data"]
        };
        foreach (var (name, spec) in services)
        {
            // The active worker removes its own service from the deployment model.
            if (name == "release-worker" || spec?["volumes"] is not JsonArray mounts)
                continue;

            foreach (var mount in mounts.Where(mount => mount?["type"]?.GetValue<string>() == "bind"))
            {
                if (mount!["source"]!.GetValue<string>().StartsWith("./", StringComparison.Ordinal))
                    continue;

                Assert.Contains(mount["target"]!.GetValue<string>(), legacyTargets.GetValueOrDefault(name) ?? []);
            }
        }
    }

    [Fact]
    public async Task PublishedComposeUsesWindowsOverridesWithoutCreatingMediaDirectories()
    {
        var model = await compose.ReadModelAsync(compose.PublishedFile, useOverrides: true, allProfiles: false);
        var services = model["services"]!;
        var movies = Assert.Single(services["jellyfin"]!["volumes"]!.AsArray(),
            mount => mount!["target"]!.GetValue<string>() == "/library/movies");
        Assert.Equal("E:/Home Media/Test Library/movies", movies!["source"]!.GetValue<string>());
        Assert.True(movies["read_only"]!.GetValue<bool>());
        Assert.False(movies["bind"]?["create_host_path"]?.GetValue<bool>() ?? false);

        var dashboardPort = Assert.Single(services["dashboard"]!["ports"]!.AsArray())!;
        Assert.Equal("192.0.2.10", dashboardPort["host_ip"]!.GetValue<string>());
        Assert.Equal("18080", dashboardPort["published"]!.GetValue<string>());
    }
}

public sealed class PublishedCompose : IAsyncLifetime
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private readonly DirectoryInfo output = Directory.CreateTempSubdirectory("home-media-compose-");

    private readonly string? ciComposeFile = Environment.GetEnvironmentVariable("HMS_TEST_COMPOSE_FILE");
    internal string PublishedFile => ciComposeFile ?? Path.Combine(output.FullName, "docker-compose.yaml");
    private string DefaultsFile => Path.Combine(output.FullName, "defaults.env");

    public async Task InitializeAsync()
    {
        await File.WriteAllTextAsync(DefaultsFile, "");
        if (ciComposeFile is null)
        {
            await RunAsync("dotnet", ["aspire", "publish", "--output-path", output.FullName, "--non-interactive", "--nologo"]);
        }
    }

    public Task DisposeAsync()
    {
        output.Delete(recursive: true);
        return Task.CompletedTask;
    }

    internal async Task<JsonObject> ReadModelAsync(string composeFile, bool useOverrides, bool allProfiles,
        bool noPathResolution = false)
    {
        var envFile = useOverrides ? Path.Combine(Root, "tests", "compose-overrides.env") : DefaultsFile;
        List<string> args = ["compose", "--project-directory", Root, "--file", composeFile, "--env-file", envFile];
        if (allProfiles)
        {
            args.AddRange(["--profile", "*"]);
        }
        args.AddRange(["config", "--format", "json"]);
        if (noPathResolution)
        {
            args.Add("--no-path-resolution");
        }

        var json = await RunAsync("docker", args, isolateComposeEnvironment: true);
        var model = JsonNode.Parse(json)!.AsObject();
        // Compose retains top-level extension fields, including templates for YAML anchors.
        foreach (var extension in model.Select(property => property.Key).Where(key => key.StartsWith("x-", StringComparison.Ordinal)).ToArray())
        {
            model.Remove(extension);
        }
        return model;
    }

    private static async Task<string> RunAsync(string executable, IEnumerable<string> args, bool isolateComposeEnvironment = false)
    {
        var command = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in args)
        {
            command.ArgumentList.Add(argument);
        }

        if (isolateComposeEnvironment)
        {
            // Environment variables from the shell take precedence over --env-file.
            string[] runtimeVariables = ["PATH", "HOME", "USERPROFILE", "SystemRoot"];
            foreach (var key in command.Environment.Keys.ToArray())
            {
                if (!runtimeVariables.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    command.Environment.Remove(key);
                }
            }
        }

        using var process = Process.Start(command) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            throw new TimeoutException($"{executable} did not finish in three minutes.");
        }

        var result = await stdout;
        var errors = await stderr;
        Assert.True(process.ExitCode == 0, $"{executable} {string.Join(' ', args)} failed ({process.ExitCode}).\n{result}\n{errors}");
        return result;
    }
}
