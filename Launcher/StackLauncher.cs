using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Launcher;

internal sealed partial class StackLauncher(string root, DockerCli docker)
{
    internal async Task StartAsync(bool activateRelease = false)
    {
        if (activateRelease)
        {
            if (!File.Exists(Path.Combine(root, ".env")))
            {
                throw new InvalidOperationException("The existing .env is required to activate a release.");
            }
        }
        else
        {
            await InstallationFiles.CreateEnvAsync(root);
        }
        var config = await docker.ConfigAsync();
        var services = config["services"]!.AsObject();
        var mediaRoot = services["radarr"]!["volumes"]!.AsArray()
            .Single(volume => volume?["target"]?.GetValue<string>() == "/data")!["source"]!.GetValue<string>();
        foreach (var folder in new[] { "movies", "anime", "tvshows", "torrents" })
        {
            Directory.CreateDirectory(Path.Combine(root, mediaRoot, folder));
        }

        var updateDirectory = Path.Combine(root, ".media-server-update");
        Directory.CreateDirectory(Path.Combine(updateDirectory, "public"));
        var stampPath = Path.Combine(updateDirectory, "dashboard-files");
        var fingerprint = DashboardFingerprint();
        var previousFingerprint = File.Exists(stampPath) ? await File.ReadAllTextAsync(stampPath) : null;
        if (previousFingerprint != fingerprint)
        {
            var running = await docker.CaptureRequiredComposeAsync("Could not check the dashboard container.",
                "ps", "--status", "running", "-q", "dashboard");
            if (!string.IsNullOrWhiteSpace(running))
            {
                await docker.RequireComposeAsync("Could not refresh the dashboard.", "up", "-d", "--force-recreate", "--no-deps", "dashboard");
            }
        }

        var core = services.Where(service => service.Key != "jellyseerr" && service.Value?["profiles"] is null)
            .Select(service => service.Key).ToArray();
        string[] pull = activateRelease ? ["--pull", "always"] : [];
        var started = await docker.ComposeAsync(["up", "-d", "--wait", "--wait-timeout", "180", .. pull, .. core]);
        if (started.ExitCode != 0)
        {
            await docker.ComposeAsync("ps", "--all");
            throw new InvalidOperationException($"Docker Compose failed to start the core services (exit code {started.ExitCode}).");
        }

        await InstallationFiles.WriteAsync(stampPath, fingerprint);
        await StartOptionalAsync("jellyseerr", pull);
        await StartOptionalAsync("byparr", pull);

        var setup = (await docker.ConfigAsync("setup"))["services"]!["setup"]!["environment"]!.AsObject();
        await ConfigureIntegrationsAsync(setup, pull);
        var lan = FindLanAddress();
        if (!activateRelease)
        {
            config = await PublishOnLanAsync(config, lan, setup);
            await InstallationFiles.WriteVersionAsync(root);
        }
        await ShowAddressesAsync(config, lan, Value(setup, "JELLYFIN_ADMIN_USER"));
    }

    private async Task StartOptionalAsync(string service, string[] pull)
    {
        if ((await docker.ComposeAsync(["up", "-d", "--no-deps", .. pull, service])).ExitCode != 0)
        {
            Console.Error.WriteLine($"Warning: {service} did not start. The core media services are still running.");
        }
    }

    private async Task ConfigureIntegrationsAsync(JsonObject setup, string[] pull)
    {
        string[] passwordKeys =
        [
            "QBITTORRENT_PASSWORD", "JELLYFIN_ADMIN_PASSWORD", "ARR_ADMIN_PASSWORD",
            "RUTRACKER_USERNAME", "RUTRACKER_PASSWORD"
        ];
        if (passwordKeys.All(key => Value(setup, key).Length == 0))
        {
            Console.WriteLine("Set QBITTORRENT_PASSWORD and JELLYFIN_ADMIN_PASSWORD in .env to enable automatic setup.");
            return;
        }

        var password = Value(setup, "QBITTORRENT_PASSWORD");
        var initial = Value(setup, "QBITTORRENT_INITIAL_PASSWORD");
        KeyValuePair<string, string>? overridePassword = null;
        if (password.Length != 0 && (initial.Length == 0 || initial == password))
        {
            var logs = await docker.CaptureComposeAsync("logs", "--no-color", "qbittorrent");
            var temporary = TemporaryPassword().Matches(logs.Output).LastOrDefault();
            if (logs.ExitCode == 0 && temporary is not null)
            {
                overridePassword = KeyValuePair.Create("QBITTORRENT_INITIAL_PASSWORD", temporary.Groups[1].Value);
            }
        }

        var result = await docker.RunAsync(["compose", "run", "--rm", "--no-deps", "-T", .. pull, "setup"],
            environment: overridePassword);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException("Integration setup failed. The media services are still running.");
        }

        if (Value(setup, "JELLYFIN_ADMIN_PASSWORD").Length != 0)
        {
            await ConfigureEnhancedAsync();
        }
    }

    private async Task ConfigureEnhancedAsync()
    {
        string[] setupCommand = ["run", "--rm", "--no-deps", "-T", "setup", "python", "-u", "/setup.py"];
        var result = await docker.ComposeAsync([.. setupCommand, "setup-jellyfin-enhanced"]);
        if (result.ExitCode == 10)
        {
            result = await docker.ComposeAsync("restart", "jellyfin");
            if (result.ExitCode == 0)
            {
                result = await docker.ComposeAsync([.. setupCommand, "configure-jellyfin-enhanced"]);
            }
        }
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine("Warning: Jellyfin Enhanced setup did not complete.");
        }
    }

    private async Task<JsonObject> PublishOnLanAsync(JsonObject config, string? lan, JsonObject setup)
    {
        var path = Path.Combine(root, ".env");
        var contents = await File.ReadAllTextAsync(path);
        if (lan is null || Value(setup, "JELLYFIN_ADMIN_PASSWORD").Length == 0 ||
            !contents.Contains(InstallationFiles.EnableLanAfterSetup, StringComparison.Ordinal) ||
            InstallationFiles.HasExplicitJellyfinBind(contents))
        {
            return config;
        }

        await docker.RequireAsync("Could not publish Jellyfin and the dashboard on the local network.",
            ["compose", "up", "-d", "--no-deps", "jellyfin", "dashboard"],
            environment: KeyValuePair.Create("JELLYFIN_BIND_IP", "0.0.0.0"));
        await InstallationFiles.WriteAsync(path,
            contents.Replace(InstallationFiles.EnableLanAfterSetup, "JELLYFIN_BIND_IP=0.0.0.0"), privateFile: true);
        return await docker.ConfigAsync();
    }

    private string DashboardFingerprint() =>
        string.Join(':', new[] { "index.html.template", "default.conf" }.Select(file =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "dashboard", file))))));

    private static string Value(JsonObject setup, string key) => setup[key]?.GetValue<string>() ?? "";

    private static string? FindLanAddress()
    {
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var properties = network.GetIPProperties();
                if (!properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any)))
                {
                    continue;
                }

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    var bytes = unicast.Address.GetAddressBytes();
                    if (bytes is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _])
                    {
                        return unicast.Address.ToString();
                    }
                }
            }
        }
        catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException)
        {
            // The local URLs still work when LAN discovery is unavailable.
        }
        return null;
    }

    private async Task ShowAddressesAsync(JsonObject config, string? lan, string username)
    {
        var services = config["services"]!;
        var dashboard = services["dashboard"]!["ports"]![0]!;
        var dashboardPort = await PublishedPortAsync(dashboard, "dashboard", "80");
        var dashboardBind = dashboard["host_ip"]?.GetValue<string>();
        if (dashboardPort is not null)
        {
            var host = IsAnyAddress(dashboardBind) ? "localhost" : dashboardBind!;
            var url = new UriBuilder("http", host, dashboardPort.Value).Uri;
            Console.WriteLine($"Dashboard: {url}");
            if (lan is not null && (IsAnyAddress(dashboardBind) || dashboardBind == lan) && host != lan)
            {
                Console.WriteLine($"Dashboard on LAN: http://{lan}:{dashboardPort}");
            }
        }

        var jellyfin = services["jellyfin"]!["ports"]!.AsArray()
            .FirstOrDefault(port => port?["target"]?.GetValue<int>() == 8096);
        var jellyfinBind = jellyfin?["host_ip"]?.GetValue<string>();
        if (lan is not null && jellyfin is not null && (IsAnyAddress(jellyfinBind) || jellyfinBind == lan) &&
            await PublishedPortAsync(jellyfin, "jellyfin", "8096") is { } jellyfinPort)
        {
            Console.WriteLine($"Jellyfin on TV: http://{lan}:{jellyfinPort}");
            Console.WriteLine($"Jellyfin username: {username}. Password: JELLYFIN_ADMIN_PASSWORD in .env");
        }
    }

    private async Task<int?> PublishedPortAsync(JsonNode binding, string service, string target)
    {
        if (int.TryParse(binding["published"]?.GetValue<string>(), out var fixedPort) && fixedPort > 0)
        {
            return fixedPort;
        }

        var result = await docker.CaptureComposeAsync("port", service, target);
        var address = result.Output.Trim();
        return result.ExitCode == 0 && int.TryParse(address[(address.LastIndexOf(':') + 1)..], out var assignedPort)
            ? assignedPort
            : null;
    }

    private static bool IsAnyAddress(string? address) => address is null or "" or "0.0.0.0" or "::";

    [GeneratedRegex(@"temporary password is provided for this session:\s*(\S+)")]
    private static partial Regex TemporaryPassword();
}
