using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;

var builder = DistributedApplication.CreateBuilder(args);
var compose = builder.AddDockerComposeEnvironment("media-stack").WithDashboard(false);

const string lan = "${LAN_BIND_IP:-127.0.0.1}";
const string jellyfinLan = "${JELLYFIN_BIND_IP:-" + lan + "}";
const string media = "${MEDIA_ROOT:-./media}";
const string timezone = "${TZ:-Europe/Ljubljana}";

Add("dashboard", "nginx:stable-alpine", service =>
{
    if (Environment.GetEnvironmentVariable("HMS_RELEASE_DASHBOARD_REVISION") is { } revision)
        service.Labels["io.github.yokoosama.homemediaserver.dashboard-revision"] = revision;
    service.Environment["NGINX_ENVSUBST_OUTPUT_DIR"] = "/usr/share/nginx/html";
    foreach (var (name, port) in new (string, int)[]
    {
        ("QBITTORRENT", 5080), ("RADARR", 7878), ("SONARR", 8989),
        ("PROWLARR", 9696), ("SEERR", 5055), ("JELLYFIN", 8096), ("BAZARR", 6767)
    })
    {
        service.Environment[name + "_PORT"] = Variable(name + "_PORT", port.ToString());
    }
    service.Ports = [Port(jellyfinLan, "DASHBOARD_PORT", 8080, 80)];
    service.Volumes =
    [
        Bind("./src/Dashboard/index.html.template", "/etc/nginx/templates/index.html.template", readOnly: true),
        Bind("./src/Dashboard/default.conf", "/etc/nginx/conf.d/default.conf", readOnly: true),
        Bind("./.media-server-update/public", "/version", readOnly: true)
    ];
});

AddBuilt("updater", "Server", service =>
{
    service.Environment["UPDATER_PASSWORD"] = Variable("UPDATER_PASSWORD");
    service.Environment["DASHBOARD_TRUST_LAN"] = Variable("DASHBOARD_TRUST_LAN", "false");
    service.Environment["QBITTORRENT_USER"] = Variable("QBITTORRENT_USER", "admin");
    service.Environment["QBITTORRENT_PASSWORD"] = Variable("QBITTORRENT_PASSWORD");
    service.Environment["JELLYFIN_ADMIN_USER"] = Variable("JELLYFIN_ADMIN_USER", "admin");
    service.Environment["JELLYFIN_ADMIN_PASSWORD"] = Variable("JELLYFIN_ADMIN_PASSWORD");
    service.Volumes =
    [
        Bind("./.media-server-update", "/queue"),
        Named("radarr", "/media-config/radarr", readOnly: true),
        Named("sonarr", "/media-config/sonarr", readOnly: true),
        Named("jellyseerr", "/media-config/seerr", readOnly: true)
    ];
    service.Environment["DOTNET_EnableDiagnostics"] = "0";
    service.ReadOnly = true;
    service.SecurityOpt = ["no-new-privileges:true"];
    service.CapDrop = ["ALL"];
    service.CapAdd = ["DAC_OVERRIDE"];
});

AddBuilt("release-worker", "Updater", service =>
{
    service.CapDrop = ["ALL"];
    service.CapAdd = ["DAC_OVERRIDE"];
    service.SecurityOpt = ["no-new-privileges:true"];
    service.Volumes =
    [
        Bind(".", "/installation"),
        Bind(Variable("DOCKER_SOCKET", "/var/run/docker.sock"), "/var/run/docker.sock")
    ];
});

Add("worker-refresh", "docker:28-cli", service =>
{
    if (Environment.GetEnvironmentVariable("HMS_RELEASE_WORKER_REFRESH_REVISION") is { } revision)
        service.Labels["io.github.yokoosama.homemediaserver.worker-refresh-revision"] = revision;
    service.Environment["MEDIA_COMPOSE_PROJECT"] = "${COMPOSE_PROJECT_NAME:-media-stack}";
    // Recreate the helper when upgrading from a release with the monitoring stack.
    service.Labels["io.github.yokoosama.homemediaserver.worker-refresh-protocol"] = "3";
    service.Command = ["sh", "/installation/src/Updater/refresh-worker.sh"];
    service.Volumes = [Bind("./", "/installation")];
});

Add("flaresolverr", "ghcr.io/flaresolverr/flaresolverr:v3.5.2", service =>
{
    service.Environment["LOG_LEVEL"] = Variable("LOG_LEVEL", "info");
    service.Environment["LOG_HTML"] = Variable("LOG_HTML", "false");
    service.Environment["CAPTCHA_SOLVER"] = Variable("CAPTCHA_SOLVER", "none");
    service.Environment["TZ"] = timezone;
    service.Ports = [Port("127.0.0.1", "PORT", 8191, 8191)];
});

Add("byparr", "ghcr.io/thephaseless/byparr:3.1.1", service =>
{
    service.ShmSize = "1gb";
    service.Tmpfs = ["/tmp:exec,mode=1777,size=1G"];
    // Check the HTTP listener without requiring the browser to reach an external site.
    service.Healthcheck = Healthcheck("5s", 10,
        "CMD", "curl", "--fail", "--silent", "--output", "/dev/null", "http://127.0.0.1:8191/");
    service.Healthcheck.StartPeriod = "90s";
});

Add("qbittorrent", "lscr.io/linuxserver/qbittorrent:5.3.1", service =>
{
    if (Environment.GetEnvironmentVariable("HMS_RELEASE_QBITTORRENT_REVISION") is { } revision)
        service.Labels["io.github.yokoosama.homemediaserver.qbittorrent-revision"] = revision;
    LinuxServerEnvironment(service);
    service.Environment["WEBUI_PORT"] = "5080";
    service.Environment["TORRENTING_PORT"] = "6881";
    service.Environment["DOCKER_MODS"] = "ghcr.io/vuetorrent/vuetorrent-lsio-mod:2.40.0";
    // Release ZIP extraction and Windows bind mounts need not preserve executable bits.
    service.Entrypoint = ["/bin/sh", "-ec",
        "mkdir -p /custom-cont-init.d && install -m 755 /hms-vuetorrent.sh /custom-cont-init.d/vuetorrent && exec /init"];
    service.Volumes =
    [
        Named("qbittorrent", "/config"),
        Bind(media + "/torrents", "/data/torrents"),
        Bind("./src/QBittorrent/enable-vuetorrent.sh", "/hms-vuetorrent.sh", readOnly: true)
    ];
    var torrentPort = Variable("TORRENT_PORT", "6881");
    service.Ports = [Port(lan, "QBITTORRENT_PORT", 5080, 5080), torrentPort + ":6881", torrentPort + ":6881/udp"];
    service.Healthcheck = Healthcheck("5s", 10, "CMD-SHELL",
        "curl --fail --silent http://127.0.0.1:5080/ | grep -qi VueTorrent");
});

AddArr("radarr", "7.0.3", 7878, useMedia: true);
AddArr("sonarr", "4.0.20", 8989, useMedia: true);
AddArr("prowlarr", "3.1.0", 9696, useMedia: false);

Add("bazarr", "lscr.io/linuxserver/bazarr:v1.6.3-ls379", service =>
{
    LinuxServerEnvironment(service);
    service.Ports = [Port(Variable("BAZARR_BIND_IP", "127.0.0.1"), "BAZARR_PORT", 6767, 6767)];
    service.Volumes = [Named("bazarr", "/config")];
    service.DependsOn["sonarr"] = new ServiceDependency { Condition = "service_healthy" };
    service.Healthcheck = Healthcheck("5s", 20,
        "CMD", "curl", "--fail", "--silent", "--output", "/dev/null", "http://127.0.0.1:6767/");
});

Add("jellyseerr", "ghcr.io/seerr-team/seerr:v3.5.2", service =>
{
    service.Init = true;
    service.User = "1000:1000";
    service.Environment["TZ"] = timezone;
    service.Volumes = [Named("jellyseerr", "/app/config")];
    service.DependsOn["jellyfin"] = new ServiceDependency { Condition = "service_healthy" };
    service.Ports = [Port(lan, "SEERR_PORT", 5055, 5055)];
    service.Healthcheck = Healthcheck("15s", 3, "CMD", "node", "-e",
        """fetch("http://127.0.0.1:5055/api/v1/settings/public").then(r => process.exit(r.ok ? 0 : 1)).catch(() => process.exit(1))""");
    service.Healthcheck.StartPeriod = "180s";
});

Add("jellyfin", "jellyfin/jellyfin:12.4", service =>
{
    service.Environment["TZ"] = timezone;
    service.Environment["JELLYFIN_CONFIG_DIR"] = "/config";
    service.Environment["JELLYFIN_DATA_DIR"] = "/config/data";
    service.Volumes =
    [
        Named("jellyfin", "/config"),
        Bind(media + "/movies", "/library/movies", readOnly: true),
        Bind(media + "/anime", "/library/anime", readOnly: true),
        Bind(media + "/tvshows", "/library/tvshows", readOnly: true)
    ];
    service.Ports = [Port(jellyfinLan, "JELLYFIN_PORT", 8096, 8096), jellyfinLan + ":7359:7359/udp", jellyfinLan + ":8920:8920"];
});

AddBuilt("setup", "Setup", service =>
{
    service.Restart = null;
    service.Profiles = ["setup"];
    foreach (var dependency in new[] { "qbittorrent", "radarr", "sonarr", "prowlarr", "jellyseerr", "jellyfin", "bazarr" })
    {
        service.DependsOn[dependency] = new ServiceDependency { Condition = "service_started" };
    }

    var defaults = new Dictionary<string, string>
    {
        ["ARR_ADMIN_USERNAME"] = "",
        ["ARR_ADMIN_PASSWORD"] = "",
        ["QBITTORRENT_USER"] = "admin",
        ["QBITTORRENT_PASSWORD"] = "",
        ["QBITTORRENT_INITIAL_PASSWORD"] = "",
        ["PUBLIC_HOST"] = "localhost",
        ["RADARR_PORT"] = "7878",
        ["SONARR_PORT"] = "8989",
        ["JELLYFIN_PORT"] = "8096",
        ["JELLYFIN_ADMIN_USER"] = "admin",
        ["JELLYFIN_ADMIN_PASSWORD"] = "",
        ["JELLYFIN_MOVIES_NAME"] = "Movies",
        ["JELLYFIN_TVSHOWS_NAME"] = "TV Shows",
        ["JELLYFIN_ANIME_NAME"] = "Anime",
        ["SEERR_ADMIN_EMAIL"] = "",
        ["SEERR_RADARR_PROFILE"] = "",
        ["SEERR_SONARR_PROFILE"] = "",
        ["SEERR_SONARR_ANIME_PROFILE"] = ""
    };
    foreach (var (name, value) in defaults)
    {
        service.Environment[name] = Variable(name, value);
    }

    // Compose must preserve explicitly empty lists.
    foreach (var name in new[] { "TV_VIDEO_FORMATS", "TV_AUDIO_FORMATS" })
        service.Environment[name] = "${" + name + "-__all__}";

    service.Volumes =
    [
        Bind("./config/jellyfin", "/desired/jellyfin", readOnly: true),
        new Volume { Name = "/setup-logs", Type = "volume", Source = "setup-logs", Target = "/setup-logs" },
        Named("radarr", "/configs/radarr", readOnly: true),
        Named("sonarr", "/configs/sonarr", readOnly: true),
        Named("bazarr", "/configs/bazarr", readOnly: true),
        Named("prowlarr", "/configs/prowlarr", readOnly: true),
        Named("jellyseerr", "/configs/seerr", readOnly: true)
    ];
});

compose.ConfigureComposeFile(file =>
{
    file.Name = "media-stack";
    file.Networks.Clear();
    foreach (var service in file.Services.Values)
    {
        service.Logging = new Logging
        {
            Driver = "json-file",
            Options = { ["max-size"] = "10m", ["max-file"] = "3" }
        };
    }

    foreach (var volume in file.Services.Values.SelectMany(service => service.Volumes)
                 .Where(volume => volume.Type == "volume").Select(volume => volume.Source!).Distinct())
    {
        file.AddVolume(new Volume { Name = volume });
    }
});

// The pinned Aspire version marks custom publish steps and their output API as experimental.
#pragma warning disable ASPIREPIPELINES001, ASPIREPIPELINES004
builder.Pipeline.AddStep("preserve-compose-mount-options", context =>
{
    var output = context.Services.GetRequiredService<IPipelineOutputService>();
    var path = Path.Combine(output.GetOutputDirectory(), "docker-compose.yaml");
    ComposeMountOptions.Apply(path);
    return Task.CompletedTask;
},
dependsOn: "publish-media-stack", requiredBy: WellKnownPipelineSteps.Publish);
#pragma warning restore ASPIREPIPELINES001, ASPIREPIPELINES004

builder.Build().Run();

void Add(string name, string image, Action<Service> configure)
{
    var tag = image.LastIndexOf(':');
    builder.AddContainer(name, image[..tag], image[(tag + 1)..])
        .PublishAsDockerComposeService((_, service) =>
        {
            service.Networks.Clear();
            service.Restart = "unless-stopped";
            configure(service);
        });
}

void AddBuilt(string name, string project, Action<Service> configure)
{
    var image = Environment.GetEnvironmentVariable($"HMS_RELEASE_{project.ToUpperInvariant()}_IMAGE");
    builder.AddDockerfile(name, "../" + project)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.Image = image;
            service.Build = image is null ? new Build { Context = "./src/" + project } : null;
            service.Networks.Clear();
            service.Restart = "unless-stopped";
            configure(service);
        });
}

void AddArr(string name, string version, int port, bool useMedia)
{
    Add(name, $"lscr.io/linuxserver/{name}:{version}", service =>
    {
        LinuxServerEnvironment(service);
        service.Ports = [Port(lan, name.ToUpperInvariant() + "_PORT", port, port)];
        service.Volumes = [Named(name, "/config")];
        service.Healthcheck = Healthcheck("5s", 20,
            "CMD", "curl", "--fail", "--silent", "--output", "/dev/null", $"http://127.0.0.1:{port}/ping");
        if (useMedia)
        {
            service.Volumes.Add(Bind(media, "/data"));
        }
    });
}

void LinuxServerEnvironment(Service service)
{
    service.Environment["PUID"] = Variable("PUID", "1000");
    service.Environment["PGID"] = Variable("PGID", "1000");
    service.Environment["TZ"] = timezone;
}

static string Variable(string name, string fallback = "") => "${" + name + ":-" + fallback + "}";

static string Port(string host, string variable, int fallback, int target) =>
    $"{host}:{Variable(variable, fallback.ToString())}:{target}";

static Volume Bind(string source, string target, bool readOnly = false) =>
    new() { Name = target, Type = "bind", Source = source, Target = target, ReadOnly = readOnly ? true : null };

static Volume Named(string service, string target, bool readOnly = false) =>
    new() { Name = target, Type = "volume", Source = service + "-config", Target = target, ReadOnly = readOnly ? true : null };

static Healthcheck Healthcheck(string interval, int retries, params string[] command) =>
    new() { Test = [.. command], Interval = interval, Timeout = "3s", StartPeriod = "20s", Retries = retries };
