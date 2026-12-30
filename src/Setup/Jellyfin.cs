using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Setup;

internal sealed partial class Jellyfin(MediaApi api, Func<string, string> env, string desired)
{
    internal const string BaseUrl = "http://jellyfin:8096";
    private const string Branding = "Branding/Configuration";
    private const string Display = "DisplayPreferences/usersettings?client=emby";

    internal (string Id, HashSet<string> Names) Configure() => WithSession((request, id) =>
    {
        ApplyServer(request);
        var names = ApplyLibraries(request);
        ApplyBranding(request);
        ApplyPreferences(request);
        return (id, names);
    }, initialize: true);

    internal T WithSession<T>(Func<Request, string, T> action, bool initialize = false)
    {
        var password = env("JELLYFIN_ADMIN_PASSWORD");
        if (password.Length == 0)
            throw new InvalidOperationException("Set JELLYFIN_ADMIN_PASSWORD to the current Jellyfin password.");
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = """MediaBrowser Client="Media Setup", Device="Docker", DeviceId="media-stack-setup", Version="1.0" """
        };
        JsonNode? Send(string route, JsonNode? payload = null, string? method = null, int timeout = 30) =>
            api.Json($"{BaseUrl}/{route}", payload, method, timeout, headers);
        var status = MediaApi.WaitFor(() =>
        {
            var result = Send("System/Info/Public");
            if (result.Text("Id").Length == 0 || result?["StartupWizardCompleted"] is not JsonValue flag ||
                !flag.TryGetValue<bool>(out _))
                throw new IOException("Jellyfin has not published its startup status yet.");
            return result!;
        }, "Jellyfin");
        var fresh = !status.Flag("StartupWizardCompleted");
        if (fresh && !initialize)
            throw new InvalidOperationException("Complete Jellyfin setup before running maintenance.");

        var username = env("JELLYFIN_ADMIN_USER");
        if (fresh)
        {
            Send("Startup/User");
            try { Send("Startup/User", Json.Object(new { Name = username, Password = password })); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden) { }
        }
        var login = Send("Users/AuthenticateByName", Json.Object(new { Username = username, Pw = password }));
        headers["Authorization"] = headers["Authorization"].TrimEnd() + $", Token=\"{login.Text("AccessToken")}\"";
        try
        {
            if (!(login?["User"]?["Policy"]).Flag("IsAdministrator"))
                throw new InvalidOperationException("JELLYFIN_ADMIN_USER must be a Jellyfin administrator.");
            if (fresh)
            {
                Send("Startup/RemoteAccess", Json.Object(new { EnableRemoteAccess = true, EnableAutomaticPortMapping = false }));
                Send("Startup/Complete", method: "POST");
            }
            return action(Send, status.Text("Id"));
        }
        finally
        {
            try { Send("Sessions/Logout", method: "POST"); }
            catch (Exception error) when (error is HttpRequestException or IOException or TimeoutException)
            { Console.Error.WriteLine("Jellyfin: could not close the setup session"); }
        }
    }

    private (string Name, string Kind, string Path)[] Libraries() =>
    [
        (env("JELLYFIN_MOVIES_NAME"), "movies", "/library/movies"),
        (env("JELLYFIN_TVSHOWS_NAME"), "tvshows", "/library/tvshows"),
        (env("JELLYFIN_ANIME_NAME"), "tvshows", "/library/anime")
    ];

    private static JsonObject[] Matches(IEnumerable<JsonObject> folders, string path) =>
        folders.Where(folder => (folder["Locations"]?.AsArray() ?? []).Any(location => location!.ToString().TrimEnd('/') == path)).ToArray();

    private HashSet<string> ApplyLibraries(Request request)
    {
        var libraries = Libraries();
        var wanted = ReadOptional("libraries.json");
        if (wanted.Any(pair => !libraries.Any(entry => entry.Path == pair.Key) || pair.Value is not JsonObject options ||
            options.ContainsKey("PathInfos")))
            throw new InvalidOperationException("libraries.json must contain portable options keyed by Compose media path.");
        if (libraries.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != libraries.Length)
            throw new InvalidOperationException("Jellyfin library names in .env must be distinct.");
        var existing = request("Library/VirtualFolders").Items().ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, kind, path) in libraries)
        {
            var options = wanted.Map(path);
            var matches = Matches(existing, path);
            if (matches.Length != 0)
            {
                if (options.Count != 0)
                {
                    if (matches.Length != 1)
                        throw new InvalidOperationException($"Multiple Jellyfin libraries use {path}; cannot apply library options.");
                    var current = matches[0].Map("LibraryOptions");
                    if (current.Merge(options))
                        request("Library/VirtualFolders/LibraryOptions", new JsonObject
                        {
                            ["Id"] = matches[0]["ItemId"]?.DeepClone(),
                            ["LibraryOptions"] = current.DeepClone()
                        }, "POST");
                }
                names.UnionWith(matches.Select(folder => folder.Text("Name")));
                continue;
            }

            if (existing.Any(folder => folder.Text("Name").Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Jellyfin library {name} already exists with another path.");
            var query = Json.Query(("name", name), ("collectionType", kind), ("paths", path), ("refreshLibrary", "true"));
            var payload = options.Count == 0 ? new JsonObject() : new JsonObject { ["LibraryOptions"] = options.DeepClone() };
            request($"Library/VirtualFolders?{query}", payload, "POST");
            names.Add(name);
        }
        return names;
    }

    internal JsonObject Export() => WithSession((request, _) =>
    {
        var branding = request(Branding)!;
        var user = request("Users/Me").Map("Configuration");
        var display = request(Display)!.AsObject();
        var folders = request("Library/VirtualFolders").Items().ToArray();
        var libraries = new JsonObject();
        foreach (var (_, _, path) in Libraries())
        {
            var matches = Matches(folders, path);
            if (matches.Length != 1)
                throw new InvalidOperationException($"Expected exactly one Jellyfin library using {path}; found {matches.Length}.");
            libraries[path] = matches[0].Map("LibraryOptions").Select(name => name != "PathInfos");
        }

        return new JsonObject
        {
            ["libraries"] = libraries, ["server"] = ExportServer(request),
            ["branding"] = Json.Object(new { LoginDisclaimer = branding.Text("LoginDisclaimer"), SplashscreenEnabled = branding.Flag("SplashscreenEnabled") }),
            ["css"] = branding.Text("CustomCss"),
            ["user"] = new JsonObject
            {
                ["configuration"] = user.Select(UserFields.Contains),
                ["display"] = display.Select(DisplayFields.Contains),
                ["web"] = display.Map("CustomPrefs").Select(PortableWeb)
            }
        };
    });

    internal string Backup() => WithSession((request, _) =>
    {
        var manifest = request("Backup/Create", Json.Object(new { Database = true, Metadata = false, Subtitles = false, Trickplay = false }), timeout: 1800);
        var path = manifest.Text("Path");
        return BackupPath().IsMatch(path) ? path : throw new InvalidOperationException("Jellyfin returned an unexpected backup archive path.");
    });

    internal void Restore(string archive)
    {
        if (!BackupName().IsMatch(archive))
            throw new InvalidOperationException("Invalid Jellyfin backup archive name.");
        WithSession((request, _) =>
        {
            if (request($"Backup/Manifest?{Json.Query(("path", archive))}") is not { } manifest ||
                manifest is JsonObject { Count: 0 })
                throw new InvalidOperationException("Jellyfin could not read the backup manifest.");
            request("Backup/Restore", Json.Object(new { ArchiveFileName = archive }));
            return true;
        });
    }

    private void ApplyPreferences(Request request)
    {
        var wanted = ReadOptional("user.json");
        var user = wanted.Map("configuration");
        var display = wanted.Map("display");
        var web = wanted.Map("web");
        if (user.Any(item => !UserFields.Contains(item.Key)) || display.Any(item => !DisplayFields.Contains(item.Key)) ||
            web.Any(item => !PortableWeb(item.Key)))
            throw new InvalidOperationException("user.json includes unsupported preferences; export a new copy.");
        if (user.Count != 0)
        {
            var current = request("Users/Me").Map("Configuration");
            if (current.Merge(user))
                request("Users/Configuration", current);
        }
        if (display.Count != 0 || web.Count != 0)
        {
            var current = request(Display)!.AsObject();
            var custom = current.Map("CustomPrefs");
            var changed = current.Merge(display);
            changed |= custom.Merge(web);
            if (changed)
            {
                current["CustomPrefs"] = custom.DeepClone();
                request(Display, current);
            }
        }
    }

    private void ApplyBranding(Request request)
    {
        var wanted = ReadOptional("branding.json");
        if (wanted.Any(pair => pair.Value is not JsonValue value || !(pair.Key switch
        {
            "LoginDisclaimer" => value.TryGetValue<string>(out _),
            "SplashscreenEnabled" => value.TryGetValue<bool>(out _),
            _ => false
        })))
            throw new InvalidOperationException("branding.json accepts LoginDisclaimer and SplashscreenEnabled.");
        var css = Path.Combine(desired, "custom.css");
        if (File.Exists(css))
            wanted["CustomCss"] = File.ReadAllText(css);
        if (wanted.Count != 0)
        {
            var current = request(Branding)!.AsObject().Select(name => name is "LoginDisclaimer" or "SplashscreenEnabled" or "CustomCss");
            if (current.Merge(wanted))
                request("System/Configuration/Branding", current);
        }
    }

    private static JsonObject ExportServer(Request request)
    {
        var output = new JsonObject();
        foreach (var (section, fields) in ServerFields)
            output[section] = request(ServerRoute(section))!.AsObject().Select(fields.Contains);
        var tasks = new JsonObject();
        foreach (var task in request("ScheduledTasks?isHidden=false").Items().Where(task => task.Text("Key").Length != 0))
            tasks[task.Text("Key")] = new JsonArray(task["Triggers"].Items().Select(trigger => (JsonNode?)trigger.Select(TriggerFields.Contains)).ToArray());
        output["tasks"] = tasks;
        return output;
    }

    private void ApplyServer(Request request)
    {
        var wanted = ReadOptional("server.json");
        foreach (var (section, value) in wanted)
        {
            if (section == "tasks")
            {
                if (value is not JsonObject schedules || schedules.Any(item => item.Value is not JsonArray triggers ||
                    triggers.Any(trigger => trigger is not JsonObject entry || !entry.ContainsKey("Type") ||
                        entry.Any(field => !TriggerFields.Contains(field.Key)))))
                    throw new InvalidOperationException("server.json contains unsupported scheduled task triggers.");
            }
            else if (!ServerFields.TryGetValue(section, out var fields) || value is not JsonObject map ||
                map.Any(item => !fields.Contains(item.Key)))
                throw new InvalidOperationException($"server.json contains unsupported {section} settings.");
        }

        foreach (var section in ServerFields.Keys)
        {
            var patch = wanted.Map(section);
            if (patch.Count == 0)
                continue;
            var route = ServerRoute(section);
            var current = request(route)!.AsObject();
            if (current.Merge(patch))
                request(route, current);
        }
        var scheduled = wanted.Map("tasks");
        if (scheduled.Count != 0)
            foreach (var task in request("ScheduledTasks?isHidden=false").Items())
                if (scheduled[task.Text("Key")] is { } triggers && !JsonNode.DeepEquals(task["Triggers"], triggers))
                    request($"ScheduledTasks/{task.Text("Id")}/Triggers", triggers);
    }

    private JsonObject ReadOptional(string name)
    {
        var path = Path.Combine(desired, name);
        return File.Exists(path) ? Json.Read(path) : [];
    }

    private static string ServerRoute(string section) => section == "general" ? "System/Configuration" : $"System/Configuration/{section}";

    private static bool PortableWeb(string name) => WebFields.Contains(name) || HomeSection().IsMatch(name);

    [GeneratedRegex(@"\Ahomesection[0-9]+\z")]
    private static partial Regex HomeSection();
    [GeneratedRegex(@"\Ajellyfin-backup-[0-9]{14}[.]zip\z")]
    private static partial Regex BackupName();
    [GeneratedRegex(@"\A/config/data/(?:data/)?backups/jellyfin-backup-[0-9]{14}[.]zip\z")]
    private static partial Regex BackupPath();
}
