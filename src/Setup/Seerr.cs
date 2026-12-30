using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Setup;

internal sealed class Seerr(MediaApi api, Func<string, string> env, string configs, string desired)
{
    private const string BaseUrl = "http://jellyseerr:5055/api/v1";
    private const string PluginName = "Jellyfin Enhanced";
    private const string PluginId = "f69e946a-4b3c-4e9a-8f0a-8d7c1b2c4d9b";

    internal void Configure(IReadOnlyCollection<Arr> apps, (string Id, HashSet<string> Names)? jellyfin)
    {
        JsonNode? Send(string route, JsonNode? payload = null, string? method = null, string? key = null) =>
            api.Json($"{BaseUrl}/{route}", payload, method, headers: Headers(key));

        var status = MediaApi.WaitFor(() => Send("settings/public"), "Seerr");
        var fresh = !status.Flag("initialized");
        if (fresh && jellyfin is null)
        {
            Console.WriteLine("Seerr: set JELLYFIN_ADMIN_PASSWORD to run automatic setup.");
            return;
        }

        var settings = Settings();
        if (fresh && settings["jellyfin"].Text("ip").Length == 0)
        {
            var login = Json.Object(new
            {
                hostname = "jellyfin", port = 8096, useSsl = false, urlBase = "",
                username = env("JELLYFIN_ADMIN_USER"), password = env("JELLYFIN_ADMIN_PASSWORD"), serverType = 2
            });
            if (env("SEERR_ADMIN_EMAIL") is { Length: > 0 } email)
                login["email"] = email;
            Send("auth/jellyfin", login);
            settings = Settings();
        }

        var key = settings["main"].Text("apiKey");
        var host = env("PUBLIC_HOST");
        if (jellyfin is { } linkedServer)
        {
            var linked = Send("settings/jellyfin", key: key);
            if (linked.Text("serverId") == linkedServer.Id)
            {
                var url = $"http://{host}:{env("JELLYFIN_PORT")}";
                if (linked.Text("externalHostname") != url)
                    Send("settings/jellyfin", Json.Object(new { externalHostname = url }), key: key);
                const string route = "settings/jellyfin/library";
                var libraries = Send(route, key: key).Items().ToArray();
                if (linkedServer.Names.Except(libraries.Select(item => item.Text("name"))).Any())
                    libraries = Send(route + "/sync", method: "POST", key: key).Items().ToArray();
                foreach (var library in libraries.Where(item => linkedServer.Names.Contains(item.Text("name")) && !item.Flag("enabled")))
                    Send($"{route}/{library.Text("id")}", Json.Object(new { enabled = true }), "PUT", key);
                var missing = linkedServer.Names.Except(libraries.Select(item => item.Text("name"))).Order().ToArray();
                if (missing.Length != 0)
                    throw new InvalidOperationException("Seerr could not find Jellyfin libraries: " + string.Join(", ", missing));
            }
            else if (fresh)
                throw new InvalidOperationException("Seerr is linked to a different media server; finish its setup in the browser.");
        }

        foreach (var arr in apps)
        {
            var service = arr.Service;
            var isRadarr = service == "radarr";
            var upper = service.ToUpperInvariant();
            var externalUrl = $"http://{host}:{env(upper + "_PORT")}{arr.BasePath}";
            var route = $"settings/{service}";
            var instances = Send(route, key: key).Items().ToArray();
            var managed = instances.Where(item => item.Text("hostname") == service).ToArray();
            var defaultInstance = managed.FirstOrDefault(item => item.Flag("isDefault") && !item.Flag("is4k"));
            var profileVariable = $"SEERR_{upper}_PROFILE";
            const string animeVariable = "SEERR_SONARR_ANIME_PROFILE";

            foreach (var instance in managed)
            {
                var patch = Json.Object(new { externalUrl });
                if (instance == defaultInstance && env(profileVariable).Length != 0)
                    SetProfile(patch, "activeProfile", Profile(arr, profileVariable));
                if (instance == defaultInstance && !isRadarr && env(animeVariable).Length != 0)
                    SetProfile(patch, "activeAnimeProfile", Profile(arr, animeVariable));
                if (instance.Merge(patch))
                    Send($"{route}/{instance.Text("id")}", instance, "PUT", key);
            }
            if (jellyfin is null || instances.Length != 0)
                continue;

            var profile = Profile(arr, profileVariable);
            var payload = Json.Object(new
            {
                name = char.ToUpperInvariant(service[0]) + service[1..], hostname = service, port = isRadarr ? 7878 : 8989,
                apiKey = arr.Key, useSsl = false, baseUrl = arr.BasePath, externalUrl,
                activeDirectory = isRadarr ? "/data/movies" : "/data/tvshows", is4k = false, isDefault = true,
                syncEnabled = true, preventSearch = false, tags = Array.Empty<int>(), tagRequests = false,
                overrideRule = Array.Empty<object>()
            });
            SetProfile(payload, "activeProfile", profile);
            if (isRadarr)
                payload["minimumAvailability"] = "released";
            else
            {
                payload.Merge(Json.Object(new
                {
                    enableSeasonFolders = true, seriesType = "standard", animeSeriesType = "anime",
                    monitorNewItems = "all", animeTags = Array.Empty<int>(), activeAnimeDirectory = "/data/anime"
                }));
                SetProfile(payload, "activeAnimeProfile", env(animeVariable).Length == 0 ? profile : Profile(arr, animeVariable));
            }
            Send(route, payload, key: key);
        }

        if (fresh)
            Send("settings/initialize", method: "POST", key: key);
        Console.WriteLine("Seerr: service connections configured");
    }

    internal int ConfigureEnhanced(Jellyfin jellyfin, bool install)
    {
        var path = Path.Combine(desired, "enhanced.json");
        if (!File.Exists(path))
            return 0;
        var integration = Json.Read(path);
        var repositoryUrl = integration.Text("repositoryUrl");
        var key = Settings()["main"].Text("apiKey");
        var linked = api.Json($"{BaseUrl}/settings/jellyfin", headers: Headers(key));

        return jellyfin.WithSession((request, id) =>
        {
            if (linked.Text("serverId") != id)
                throw new InvalidOperationException("Seerr must be linked to this Jellyfin server.");
            return ApplyEnhanced(request, integration, repositoryUrl, key, install);
        });
    }

    internal static int ApplyEnhanced(Request request, JsonObject integration, string repositoryUrl, string key, bool install)
    {
        var plugin = request("Plugins").Items().FirstOrDefault(item =>
            Guid.TryParse(item.Text("Id"), out var id) && id == Guid.Parse(PluginId) && item.Text("Status") != "Superseded");
        if (plugin is null && install)
        {
            var repositories = request("Repositories")!.AsArray();
            var repository = repositories.Items().FirstOrDefault(item => item.Text("Url") == repositoryUrl);
            if (repository is null)
            {
                repositories.Add(Json.Object(new { Name = PluginName, Url = repositoryUrl, Enabled = true }));
                request("Repositories", repositories);
            }
            else if (!repository.Flag("Enabled"))
                throw new InvalidOperationException("The Jellyfin Enhanced repository is disabled.");
            var query = Json.Query(("repositoryUrl", repositoryUrl), ("assemblyGuid", PluginId));
            request($"Packages/Installed/Jellyfin%20Enhanced?{query}", method: "POST", timeout: 90);
            Console.WriteLine("Jellyfin Enhanced: package installed, restarting Jellyfin to load it");
            return 10;
        }

        if (plugin is null)
            throw new InvalidOperationException("Jellyfin Enhanced was not found after restart.");
        if (plugin.Text("Status") == "Restart" && install)
            return 10;
        if (plugin.Text("Status") != "Active")
            throw new InvalidOperationException($"Jellyfin Enhanced has status {plugin.Text("Status")}.");

        var route = $"Plugins/{PluginId}/Configuration";
        var config = request(route)!.AsObject();
        var desired = integration.Map("settings").DeepClone().AsObject();
        desired["JellyseerrApiKey"] = key;
        var names = config.ToDictionary(entry => entry.Key, entry => entry.Key, StringComparer.OrdinalIgnoreCase);
        var update = new JsonObject(desired.Select(item =>
            KeyValuePair.Create(names.GetValueOrDefault(item.Key, item.Key), item.Value?.DeepClone())));
        if (config.Merge(update))
        {
            request(route, config);
            var saved = request(route)!.AsObject().ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var unsaved = integration.Map("settings").Where(item => !JsonNode.DeepEquals(saved.GetValueOrDefault(item.Key), item.Value))
                .Select(item => item.Key).ToArray();
            if (unsaved.Length != 0)
                throw new InvalidOperationException("Jellyfin Enhanced did not save: " + string.Join(", ", unsaved));
        }
        return 0;
    }

    private JsonObject Settings() => Json.Read(Path.Combine(configs, "seerr", "settings.json"));

    private JsonObject Profile(Arr arr, string variable)
    {
        var profiles = arr.Call("qualityprofile").Items().ToArray();
        var name = env(variable);
        return profiles.Where(item => name.Length == 0 || item.Text("name") == name)
            .MinBy(item => item["id"]!.GetValue<int>())
            ?? throw new InvalidOperationException($"No quality profile matches {variable}={name}.");
    }

    private static void SetProfile(JsonObject payload, string key, JsonObject profile)
    {
        payload[key + "Id"] = profile["id"]?.DeepClone();
        payload[key + "Name"] = profile.Text("name");
    }

    private static IReadOnlyDictionary<string, string>? Headers(string? key) =>
        string.IsNullOrEmpty(key) ? null : new Dictionary<string, string> { ["X-Api-Key"] = key };
}
