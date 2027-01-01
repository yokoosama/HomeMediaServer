using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Updater;

internal sealed partial class ComposeDeployment(DockerCli docker, CancellationToken token)
{
    internal async Task PrepareImagesAsync(string root, string staging, Func<string, Task> progress)
    {
        // Use the incoming defaults and the installation's overrides without publishing any files.
        List<string> args =
        [
            "compose", "--project-directory", root, "-f", Path.Combine(staging, "docker-compose.yml"),
            "--env-file", Path.Combine(staging, ".env.example")
        ];
        var localEnv = Path.Combine(root, ".env");
        if (File.Exists(localEnv))
        {
            args.AddRange(["--env-file", localEnv]);
        }
        args.AddRange(["--profile", "*"]);
        var rendered = await docker.RequireAsync("Could not read the incoming Compose configuration.",
            [.. args, "config", "--format", "json", "--no-path-resolution"], capture: true);
        var services = JsonNode.Parse(rendered)!["services"]!.AsObject();
        if (services.Any(service => service.Value?["build"] is not null))
        {
            return;
        }

        // Include setup and release-worker so their later hand-off can use local images too.
        await progress("Загружаются недостающие образы релиза.");
        await docker.RequireAsync("Could not download the release images.",
            [.. args, "--parallel", "1", "pull", "--policy", "missing"]);
    }

    internal async Task ActivateAsync(string root, CancellationToken cancellationToken, Func<string, Task>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var model = await RenderAsync();
        var services = model.Configuration["services"]!.AsObject();
        var prebuilt = services.All(service => service.Value?["build"] is null);
        var order = StartupOrder(services);
        if (order.Length == 0)
        {
            throw new InvalidOperationException("The release has no services to start.");
        }

        if (prebuilt)
        {
            await StartServicesAsync(model.Docker, order, prebuilt: true, progress);
            return;
        }

        await model.Docker.RequireComposeAsync("Could not build the release services.",
            "--parallel", "1", "--profile", "setup", "build", "updater", "setup");
        await StartServicesAsync(model.Docker, order.Where(service =>
            service is not ("jellyseerr" or "updater")).ToArray(), prebuilt: false, progress);

        // Bind-mounted individual files may still refer to the old inode after an atomic replacement.
        await model.Docker.RequireComposeAsync("Could not reload the dashboard and request API.",
            "up", "-d", "--no-deps", "--force-recreate", "dashboard", "updater");
        if (services.ContainsKey("jellyseerr") &&
            (await model.Docker.ComposeAsync("up", "-d", "--no-deps", "jellyseerr")).ExitCode != 0)
        {
            Console.Error.WriteLine("Optional service jellyseerr could not start.");
        }

        var setup = services["setup"]?["environment"];
        var credentials = new[] { "QBITTORRENT_PASSWORD", "JELLYFIN_ADMIN_PASSWORD", "ARR_ADMIN_PASSWORD", "RUTRACKER_USERNAME", "RUTRACKER_PASSWORD" };
        if (setup is null || (!services.ContainsKey("bazarr") &&
            credentials.All(key => string.IsNullOrEmpty(setup[key]?.GetValue<string>()))))
        {
            return;
        }

        await ConfigureServicesAsync(model);
        if (!string.IsNullOrEmpty(setup["JELLYFIN_ADMIN_PASSWORD"]?.GetValue<string>()))
        {
            string[] command = ["run", "--rm", "--no-deps", "-T", "setup"];
            var enhanced = await model.Docker.ComposeAsync([.. command, "setup-jellyfin-enhanced"]);
            if (enhanced.ExitCode == 10 && (await model.Docker.ComposeAsync("restart", "jellyfin")).ExitCode == 0)
            {
                enhanced = await model.Docker.ComposeAsync([.. command, "configure-jellyfin-enhanced"]);
            }
            if (enhanced.ExitCode != 0)
            {
                Console.Error.WriteLine("Optional Jellyfin Enhanced setup did not complete.");
            }
        }
    }

    internal static string[] StartupOrder(JsonObject services)
    {
        string[] preferred =
        [
            "updater", "dashboard", "worker-refresh",
            "qbittorrent", "flaresolverr", "prowlarr", "radarr", "sonarr", "bazarr",
            "jellyfin", "jellyseerr", "byparr"
        ];
        return preferred.Concat(services.Select(service => service.Key))
            .Distinct(StringComparer.Ordinal)
            .Where(name => name != "release-worker" && services[name] is JsonObject spec && spec["profiles"] is null)
            .ToArray();
    }

    private static async Task StartServicesAsync(DockerCli docker, string[] services, bool prebuilt, Func<string, Task>? progress)
    {
        for (var index = 0; index < services.Length; index++)
        {
            var service = services[index];
            if (progress is not null)
            {
                await progress($"Запускается {service} ({index + 1} из {services.Length}).");
            }
            Console.WriteLine($"Starting release service: {service}");
            var optional = service is "byparr" or "jellyseerr" or "bazarr" or "flaresolverr" or "grafana" or "loki" or "alloy";
            var args = new List<string> { "--parallel", "1", "up", "-d", "--pull", prebuilt ? "never" : "always" };
            if (prebuilt)
            {
                // Compose compares the desired configuration and image to the running container.
                // Keep each invocation scoped to the current service.
                args.AddRange(["--no-build", "--no-deps"]);
            }
            if (!optional)
            {
                args.AddRange(["--wait", "--wait-timeout", "600"]);
            }
            args.Add(service);

            if (optional)
            {
                var result = await docker.ComposeAsync([.. args]);
                if (result.ExitCode != 0)
                {
                    Console.Error.WriteLine($"Optional service {service} could not start.");
                }
            }
            else
            {
                await docker.RequireComposeAsync($"Could not start release service {service}.", [.. args]);
            }
        }
    }

    internal async Task ConfigureAsync(string root, bool onlyIfNeeded)
    {
        token.ThrowIfCancellationRequested();
        using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var release = Path.Combine(root, "release-version.json");
        var revision = File.Exists(release) ? await File.ReadAllTextAsync(release, token) : null;
        var marker = Path.Combine(root, ".media-server-update", "configured-release.json");
        if (onlyIfNeeded && revision is not null && File.Exists(marker) &&
            await File.ReadAllTextAsync(marker, token) == revision)
        {
            return;
        }

        using var model = await RenderAsync();
        await ConfigureServicesAsync(model);
        if (revision is not null)
        {
            await InstallationFiles.WriteAsync(marker, revision);
        }
    }

    private static async Task ConfigureServicesAsync(DeploymentModel model)
    {
        var setup = model.Configuration["services"]?["setup"];
        if (setup is null)
        {
            return;
        }

        var environment = setup["environment"];
        var initial = environment?["QBITTORRENT_INITIAL_PASSWORD"]?.GetValue<string>();
        var password = environment?["QBITTORRENT_PASSWORD"]?.GetValue<string>();
        var args = new List<string> { "run", "--rm", "--no-deps", "-T" };
        if (!string.IsNullOrEmpty(password) && (string.IsNullOrEmpty(initial) || initial == password))
        {
            var logs = await model.Docker.CaptureComposeAsync("logs", "--no-color", "qbittorrent");
            var temporary = TemporaryPassword().Matches(logs.Output).LastOrDefault();
            if (logs.ExitCode == 0 && temporary is not null)
            {
                args.AddRange(["-e", "QBITTORRENT_INITIAL_PASSWORD=" + temporary.Groups[1].Value]);
            }
        }
        args.Add("setup");
        await model.Docker.RequireComposeAsync("Could not configure the release.", [.. args]);
    }

    internal async Task<DeploymentModel> RenderAsync()
    {
        var worker = await InspectContainerAsync(Environment.MachineName);
        var project = worker["Config"]?["Labels"]?["com.docker.compose.project"]?.GetValue<string>();
        if (string.IsNullOrEmpty(project))
        {
            throw new InvalidOperationException("The updater must run in the Compose project it updates.");
        }
        var rendered = await docker.CaptureRequiredComposeAsync("Could not render the Compose project.",
            "--project-name", project, "--profile", "*", "config", "--format", "json", "--no-path-resolution");
        var config = JsonNode.Parse(rendered)!.AsObject();
        ExcludeRunningUpdater(config);
        var mounts = BindMounts(worker);
        if (!mounts.TryGetValue("/installation", out var hostRoot))
        {
            throw new InvalidOperationException("The updater cannot locate its installation bind mount on the Docker host.");
        }

        foreach (var (service, spec) in config["services"]!.AsObject())
        {
            token.ThrowIfCancellationRequested();
            if (spec?["build"] is JsonObject build && build["context"]?.GetValue<string>() is { } context)
            {
                if (!context.StartsWith("./src/", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Unexpected build context for {service}.");
                }
                build["context"] = HostPath("/installation", context);
            }
            if (spec?["volumes"] is not JsonArray volumes)
            {
                continue;
            }

            Dictionary<string, string>? existing = null;
            foreach (var volume in volumes)
            {
                if (volume?["type"]?.GetValue<string>() != "bind")
                {
                    continue;
                }

                var source = volume["source"]!.GetValue<string>();
                var target = volume["target"]!.GetValue<string>();
                if (source.StartsWith("./", StringComparison.Ordinal))
                {
                    volume["source"] = HostPath(hostRoot, source.Replace("$$", "$")).Replace("$", "$$");
                }
                else
                {
                    if (existing is null)
                    {
                        var id = await docker.CaptureRequiredComposeAsync("Could not locate existing media mounts.",
                            "--project-name", project, "--profile", "*", "ps", "--all", "-q", service);
                        if (string.IsNullOrWhiteSpace(id) && service == "bazarr" && target == "/data")
                        {
                            // On first deployment, Radarr already mounts the same library at /data.
                            id = await docker.CaptureRequiredComposeAsync("Could not locate Radarr's media mount.",
                                "--project-name", project, "ps", "--all", "-q", "radarr");
                        }
                        existing = id.Trim().Length != 0 ? BindMounts(await InspectContainerAsync(id.Trim())) : [];
                    }
                    volume["source"] = existing.TryGetValue(target, out var mounted)
                        ? mounted.Replace("$", "$$")
                        : throw new InvalidOperationException($"Start {service} from the host once to resolve its external mount at {target}.");
                }
            }
        }
        return await DeploymentModel.CreateAsync(config, docker);
    }

    internal static void ExcludeRunningUpdater(JsonObject config) =>
        config["services"]!.AsObject().Remove("release-worker");

    internal static string HostPath(string hostRoot, string relative)
    {
        if (!relative.StartsWith("./", StringComparison.Ordinal) || relative[2..].Split('/').Any(part => part is ".." or ".") ||
            relative.Contains('\\') || relative.Contains(':'))
        {
            throw new InvalidOperationException($"Invalid relative Compose bind mount: {relative}.");
        }
        return hostRoot.TrimEnd('/', '\\') + "/" + relative[2..];
    }

    private async Task<JsonObject> InspectContainerAsync(string container)
    {
        var json = await docker.RequireAsync("Could not read the running container.",
            ["inspect", "--type", "container", container], capture: true);
        return JsonNode.Parse(json)!.AsArray().Single()!.AsObject();
    }

    private static Dictionary<string, string> BindMounts(JsonObject container) =>
        container["Mounts"]!.AsArray()
            .Where(mount => mount?["Type"]?.GetValue<string>() == "bind")
            .ToDictionary(mount => mount!["Destination"]!.GetValue<string>(), mount => mount!["Source"]!.GetValue<string>());

    [GeneratedRegex(@"temporary password is provided for this session:\s*(\S+)")]
    private static partial Regex TemporaryPassword();
}

internal sealed class DeploymentModel(JsonObject configuration, DockerCli docker, string directory) : IDisposable
{
    internal JsonObject Configuration { get; } = configuration;
    internal DockerCli Docker { get; } = docker;

    internal static async Task<DeploymentModel> CreateAsync(JsonObject config, DockerCli docker)
    {
        var directory = Directory.CreateTempSubdirectory("compose-release-");
        try
        {
            var model = Path.Combine(directory.FullName, "compose.json");
            // docker compose config already escapes interpolated dollar signs for reuse.
            await InstallationFiles.WriteAsync(model, config.ToJsonString(), privateFile: true);
            return new DeploymentModel(config, docker.WithModel(model), directory.FullName);
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
