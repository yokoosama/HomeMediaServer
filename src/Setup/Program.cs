using System.Text.Json;
using HomeMediaServer.Setup;

static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";

using var http = MediaApi.NewClient();
var api = new MediaApi(http);
const string configs = "/configs";
const string desired = "/desired/jellyfin";
var jellyfin = new Jellyfin(api, Env, desired);
var seerr = new Seerr(api, Env, configs, desired);
using var log = SetupLog.Open("/setup-logs");
var command = args.FirstOrDefault();
var operation = command switch
{
    null => "configure-services",
    "setup-jellyfin-enhanced" or "configure-jellyfin-enhanced" or "export-jellyfin" or
        "backup-jellyfin" or "restore-jellyfin" or "--help" => command,
    _ => "unknown-command"
};
var output = Console.Out;
var errors = Console.Error;
if (log is not null)
{
    Console.SetError(log.Mirror(errors, "error", operation));
    // Export and backup callers consume stdout as JSON or as an archive name.
    if (command is not ("export-jellyfin" or "backup-jellyfin"))
    {
        Console.SetOut(log.Mirror(output, "info", operation));
    }
}

try
{
    log?.Write($"Starting setup: {operation}", "info", operation, "started");
    var result = Run();
    var status = result switch { 0 => "succeeded", 10 => "restart-required", _ => "failed" };
    log?.Write($"Setup finished: {operation}, exit code {result}", result is 0 or 10 ? "info" : "error", operation, status);
    return result;
}
catch (Exception error)
{
    log?.Write(error.ToString(), "error", operation, "failed");
    throw;
}
finally
{
    Console.SetOut(output);
    Console.SetError(errors);
}

int Run()
{
    try
    {
        switch (args)
        {
            case []:
                Configure();
                break;
            case ["export-jellyfin"]:
                Console.WriteLine(jellyfin.Export().ToJsonString());
                break;
            case ["backup-jellyfin"]:
                Console.WriteLine(jellyfin.Backup());
                break;
            case ["restore-jellyfin", var archive]:
                jellyfin.Restore(archive);
                break;
            case ["setup-jellyfin-enhanced"]:
                return seerr.ConfigureEnhanced(jellyfin, install: true);
            case ["configure-jellyfin-enhanced"]:
                return seerr.ConfigureEnhanced(jellyfin, install: false);
            case ["--help"]:
                Console.WriteLine("Setup commands: export-jellyfin, backup-jellyfin, restore-jellyfin ARCHIVE, setup-jellyfin-enhanced, configure-jellyfin-enhanced.");
                break;
            default:
                throw new InvalidOperationException("Invalid setup command. Run with --help for the available commands.");
        }
        return 0;
    }
    catch (Exception error) when (SetupWorkflow.ExpectedFailure(error))
    {
        Console.Error.WriteLine($"Setup failed: {error.Message}");
        return 1;
    }
}

void Configure()
{
    var tvFormats = new TvFormats(Environment.GetEnvironmentVariable);
    var password = Env("QBITTORRENT_PASSWORD");
    var jellyfinPassword = Env("JELLYFIN_ADMIN_PASSWORD");
    var trackerUser = Env("RUTRACKER_USERNAME").Trim();
    var trackerPassword = Env("RUTRACKER_PASSWORD");
    var arrUser = Env("ARR_ADMIN_USERNAME") is { Length: > 0 } user ? user : Env("JELLYFIN_ADMIN_USER");
    var arrPassword = Env("ARR_ADMIN_PASSWORD") is { Length: > 0 } ownPassword ? ownPassword : jellyfinPassword;
    Arr Open(string name, int port, string version) => MediaApi.WaitFor(() => new Arr(api, configs, name, port, version), name);
    Arr? prowlarr = null;
    if (password.Length != 0)
    {
        QBittorrent.Configure(Env("QBITTORRENT_USER"), password, Env("QBITTORRENT_INITIAL_PASSWORD"));
        prowlarr = Open("prowlarr", 9696, "v1");
    }

    var apps = new List<Arr>();
    (string Name, int Port, string[] Folders, string Category)[] services =
    [
        ("radarr", 7878, ["movies"], "moviecategory"),
        ("sonarr", 8989, ["tvshows", "anime"], "tvcategory")
    ];
    foreach (var (name, port, folders, category) in services)
    {
        var arr = Open(name, port, "v3");
        foreach (var folder in folders)
            arr.AddRoot($"/data/{folder}");
        tvFormats.Apply(arr.Call);
        if (prowlarr is not null)
        {
            var fields = Json.Object(new { host = "qbittorrent", port = 5080, username = Env("QBITTORRENT_USER"), password });
            fields[category] = name;
            arr.AddIntegration("downloadclient", "QBittorrent", "qBittorrent", fields,
                Json.Object(new { enable = true, removeCompletedDownloads = true }));
            arr.EnableCompletedTorrentCleanup();
            prowlarr.AddIntegration("applications", name, char.ToUpperInvariant(name[0]) + name[1..],
                Json.Object(new { prowlarrurl = prowlarr.Url, baseurl = arr.Url, apikey = arr.Key }),
                Json.Object(new { syncLevel = "fullSync" }));
        }
        apps.Add(arr);
    }
    SetupWorkflow.ConfigureConnections(
        () => jellyfinPassword.Length != 0 ? jellyfin.Configure() : null,
        server => seerr.Configure(apps, server));
    if (trackerUser.Length != 0 && trackerPassword.Length != 0)
    {
        ConfigureIndexer("RuTracker (Byparr)", arr =>
        {
            MediaApi.WaitFor(() => api.Send("http://byparr:8191/health", timeout: 5), "Byparr");
            arr.ConfigureRuTracker(trackerUser, trackerPassword);
        });
        ConfigureIndexer("RuTracker (FlareSolverr)", arr =>
        {
            MediaApi.WaitFor(() => api.Send("http://flaresolverr:8191/", timeout: 5), "FlareSolverr");
            arr.ConfigureRuTracker(trackerUser, trackerPassword, fallback: true);
        });
    }
    else if (trackerUser.Length != 0 || trackerPassword.Length != 0)
        Console.WriteLine("RuTracker setup skipped: set both RUTRACKER_USERNAME and RUTRACKER_PASSWORD in .env.");

    ConfigureIndexer("NNM-Club", arr => arr.AddIndexer("noname-club", 40));
    ConfigureIndexer("Nyaa.si", arr => arr.AddIndexer("nyaasi", 45));
    ConfigureIndexer("RuTor", arr => arr.AddIndexer("rutor", 41));
    ConfigureIndexer("MegaPeer", arr => arr.AddIndexer("megapeer", 43));
    ConfigureIndexer("NewStudio", arr => arr.AddIndexer("newstudio", 42));
    ConfigureLoginIndexer("Kinozal", "kinozal", 44, "KINOZAL");
    ConfigureLoginIndexer("DXP", "dxp", 41, "DXP");
    ConfigureLoginIndexer("AnimeLayer", "animelayer", 42, "ANIMELAYER");
    ConfigureLoginIndexer("AniDub", "anidub", 46, "ANIDUB", implementation: "anidub");

    var belkaCookie = Env("ANIMEBYBELKA_COOKIE");
    var belkaUserAgent = Env("ANIMEBYBELKA_USER_AGENT");
    if (HasCredentials("Anime by Belka", belkaCookie, belkaUserAgent, "ANIMEBYBELKA_COOKIE", "ANIMEBYBELKA_USER_AGENT"))
        ConfigureIndexer("Anime by Belka", arr => arr.AddIndexer("animebybelka", 43,
            Json.Object(new { cookie = belkaCookie, useragent = belkaUserAgent })));

    void ConfigureLoginIndexer(string name, string definitionName, int priority, string prefix, string implementation = "cardigann")
    {
        var userVariable = $"{prefix}_USERNAME";
        var passwordVariable = $"{prefix}_PASSWORD";
        var username = Env(userVariable).Trim();
        var indexerPassword = Env(passwordVariable);
        if (HasCredentials(name, username, indexerPassword, userVariable, passwordVariable))
            ConfigureIndexer(name, arr => arr.AddIndexer(definitionName, priority,
                Json.Object(new { username, password = indexerPassword }), implementation));
    }

    static bool HasCredentials(string name, string first, string second, string firstVariable, string secondVariable)
    {
        if (first.Length != 0 && second.Length != 0)
            return true;
        if (first.Length != 0 || second.Length != 0)
            Console.WriteLine($"{name} setup skipped: set both {firstVariable} and {secondVariable} in .env.");
        return false;
    }

    void ConfigureIndexer(string name, Action<Arr> configure)
    {
        try
        {
            prowlarr ??= Open("prowlarr", 9696, "v1");
            configure(prowlarr);
        }
        catch (Exception error) when (SetupWorkflow.ExpectedFailure(error))
        {
            Console.WriteLine($"{name} setup skipped: {error.Message}");
        }
    }

    if (arrPassword.Length != 0)
    {
        prowlarr ??= Open("prowlarr", 9696, "v1");
        foreach (var arr in apps.Append(prowlarr))
            arr.ConfigureLogin(arrUser, arrPassword);
    }

    new Bazarr(api, Path.Combine(configs, "bazarr", "config", "config.yaml")).Configure(apps);
}

namespace HomeMediaServer.Setup
{
    internal static class SetupWorkflow
    {
        internal static bool ExpectedFailure(Exception error) => error is IOException or HttpRequestException or
            TimeoutException or InvalidOperationException or JsonException or ArgumentException or
            System.Xml.XmlException;

        internal static void ConfigureConnections(Func<(string Id, HashSet<string> Names)?> configureJellyfin,
            Action<(string Id, HashSet<string> Names)?> configureSeerr)
        {
            var jellyfin = configureJellyfin();
            try { configureSeerr(jellyfin); }
            catch (Exception error) when (ExpectedFailure(error))
            {
                Console.WriteLine($"Seerr setup failed: {error.Message}. Continuing without Seerr. Check 'docker compose logs --tail 60 jellyseerr'.");
            }
        }
    }
}
