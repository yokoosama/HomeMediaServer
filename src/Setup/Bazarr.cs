using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Setup;

internal sealed class Bazarr(MediaApi api, string configFile)
{
    private const string Api = "http://bazarr:6767/api/";
    private const string ProfileName = "HomeMediaServer ru/en";
    private IReadOnlyDictionary<string, string> headers = new Dictionary<string, string>();

    internal void Configure(IReadOnlyCollection<Arr> apps)
    {
        var settings = MediaApi.WaitFor(() =>
        {
            // Bazarr generates this key on first start. The setup mount is read-only.
            var match = Regex.Match(File.ReadAllText(configFile), @"(?m)^auth:\r?\n(?:^ +[^\r\n]*\r?\n)*?^ +apikey: ([a-fA-F0-9]+)\r?$");
            if (!match.Success)
                throw new IOException("Bazarr has not written its API key.");
            headers = new Dictionary<string, string> { ["X-Api-Key"] = match.Groups[1].Value };
            return Get("system/settings")!.AsObject();
        }, "Bazarr");

        var profiles = Get("system/languages/profiles")!.AsArray();
        var profile = profiles.Items().FirstOrDefault(item => item.Text("name") == ProfileName);
        var form = new List<KeyValuePair<string, string>>();
        void Set(string section, string name, string value)
        {
            if (!string.Equals(settings[section].Text(name), value, StringComparison.OrdinalIgnoreCase))
                form.Add(new($"settings-{section}-{name}", value));
        }

        if (profile is null)
        {
            var id = profiles.Items().Select(item => item["profileId"]!.GetValue<int>()).DefaultIfEmpty().Max() + 1;
            var items = new[] { "ru", "en" }.Select((language, index) => new
            {
                id = index + 1, language, forced = "False", hi = "False", audio_exclude = "False"
            });
            profile = Json.Object(new
            {
                profileId = id, name = ProfileName, cutoff = (int?)null, originalFormat = 0,
                mustContain = Array.Empty<string>(), mustNotContain = Array.Empty<string>(), items
            });
            var firstProfile = profiles.Count == 0;
            foreach (var existing in profiles.Items().Where(item => item["groups"] is JsonArray))
                existing["items"] = new JsonObject { ["groups"] = existing["groups"]!.DeepClone() };
            profiles.Add(profile);
            form.Add(new("languages-profiles", profiles.ToJsonString()));

            if (firstProfile)
            {
                Set("general", "single_language", "false");
                Set("general", "subfolder", "current");
                Set("general", "utf8_encode", "true");
                Set("general", "use_embedded_subs", "false");
                Set("general", "upgrade_subs", "false");
                Set("subsync", "use_subsync", "true");
                Set("subsync", "no_fix_framerate", "true");
                Set("subsync", "quality_max_offset_seconds", "15");
            }
        }

        var profileId = profile.Text("profileId");
        var languages = Get("system/languages")!.Items().Where(item => item.Flag("enabled"))
            .Select(item => item.Text("code2")).ToHashSet(StringComparer.Ordinal);
        if (!languages.Contains("ru") || !languages.Contains("en"))
            form.AddRange(languages.Union(["ru", "en"]).Select(language => new KeyValuePair<string, string>("languages-enabled", language)));

        if (settings["general"]?["enabled_providers"] is JsonArray { Count: 0 })
        {
            form.Add(new("settings-general-enabled_providers", "bsplayer"));
            form.Add(new("settings-general-enabled_providers", "yavkanet"));
        }

        foreach (var arr in apps)
        {
            var uri = new Uri(arr.Url);
            Set("general", "use_" + arr.Service, "true");
            Set(arr.Service, "ip", uri.Host);
            Set(arr.Service, "port", uri.Port.ToString(CultureInfo.InvariantCulture));
            Set(arr.Service, "base_url", arr.BasePath);
            Set(arr.Service, "apikey", arr.Key);
        }

        var defaults = new Dictionary<string, string>();
        foreach (var type in new[] { "movie", "serie" })
        {
            var name = type + "_default_profile";
            var current = settings["general"].Text(name);
            var id = string.IsNullOrEmpty(current) || !settings["general"].Flag(type + "_default_enabled") ? profileId : current;
            defaults[type] = id;
            Set("general", type + "_default_enabled", "true");
            Set("general", name, id);
        }

        if (form.Count != 0)
            Post("system/settings", form);

        VerifyConnections(apps.Select(arr => arr.Service), () => Get("system/status", timeout: 60),
            () => Thread.Sleep(TimeSpan.FromSeconds(10)));

        AssignMissingProfiles("movies", "radarrId", "radarrid", defaults["movie"]);
        AssignMissingProfiles("series", "sonarrSeriesId", "seriesid", defaults["serie"]);

        Console.WriteLine("Bazarr: Radarr, Sonarr and ru/en subtitle profile configured.");
    }

    internal static void VerifyConnections(IEnumerable<string> services, Func<JsonNode?> readStatus, Action wait)
    {
        const int maxAttempts = 5;
        var pending = services.ToList();
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (attempt > 1)
                wait();

            var affected = string.Join(", ", pending);
            var context = $"Bazarr: connection check for {affected}, attempt {attempt}/{maxAttempts}";
            try
            {
                if (readStatus() is not JsonObject response || response["data"] is not JsonObject status)
                {
                    Console.WriteLine($"{context}: /api/system/status did not return a data object.");
                    continue;
                }

                foreach (var service in pending.ToArray())
                {
                    var value = status[service + "_version"];
                    var version = value is JsonValue json && json.TryGetValue<string>(out var text) ? text : null;
                    if (Version.TryParse(version, out var verified))
                    {
                        Console.WriteLine($"Bazarr: verified connection to {service} (version {verified}) on attempt {attempt}/{maxAttempts}.");
                        pending.Remove(service);
                        continue;
                    }

                    var problem = value is null || version == "" ? "missing" :
                        version == "unknown" ? "unknown (Bazarr could not determine the version)" : "invalid";
                    Console.WriteLine($"Bazarr: connection check for {service}, attempt {attempt}/{maxAttempts}: {service}_version is {problem}.");
                }

                if (pending.Count == 0)
                    return;
            }
            catch (TimeoutException)
            {
                Console.WriteLine($"{context}: /api/system/status timed out.");
            }
            catch (System.Text.Json.JsonException)
            {
                Console.WriteLine($"{context}: /api/system/status returned invalid JSON.");
            }
            catch (HttpRequestException error)
            {
                if (error.StatusCode is { } code)
                {
                    Console.WriteLine($"{context}: /api/system/status returned HTTP {(int)code}.");
                    if ((int)code is >= 400 and < 500 and not (408 or 429))
                        throw new InvalidOperationException($"Bazarr could not verify its connection to {affected}: HTTP {(int)code}.");
                }
                else
                {
                    Console.WriteLine($"{context}: /api/system/status request failed ({error.HttpRequestError}).");
                }
            }
        }

        throw new InvalidOperationException($"Bazarr could not verify its connection to {string.Join(", ", pending)} after {maxAttempts} attempts. Check the preceding Bazarr connection logs.");
    }

    private void AssignMissingProfiles(string route, string idField, string argument, string profileId)
    {
        var data = Get(route)?["data"];
        var ids = data.Items().Where(item => item["profileId"] is null)
            .Select(item => item.Text(idField));
        foreach (var batch in ids.Chunk(100))
        {
            var form = batch.Select(id => new KeyValuePair<string, string>(argument, id))
                .Concat(batch.Select(_ => new KeyValuePair<string, string>("profileid", profileId)));
            Post(route, form);
        }
    }

    private JsonNode? Get(string route, int timeout = 30) => api.Json(Api + route, timeout: timeout, headers: headers);

    private void Post(string route, IEnumerable<KeyValuePair<string, string>> form)
    {
        using var content = new FormUrlEncodedContent(form);
        api.Send(Api + route, content, timeout: 90, headers: headers);
    }
}
