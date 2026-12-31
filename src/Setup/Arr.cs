using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace HomeMediaServer.Setup;

internal sealed class Arr
{
    private readonly Request request;

    internal Arr(MediaApi api, string files, string service, int port, string version)
    {
        Service = service;
        var file = XDocument.Load(Path.Combine(files, service, "config.xml"));
        Key = (string?)file.Root?.Element("ApiKey") ?? throw new IOException($"{service} has not written its API key.");
        BasePath = ((string?)file.Root?.Element("UrlBase") ?? "").TrimEnd('/');
        Url = $"http://{service}:{port}{BasePath}";
        var headers = new Dictionary<string, string> { ["X-Api-Key"] = Key };
        request = (route, payload, method, timeout) => api.Json($"{Url}/api/{version}/{route}", payload, method, timeout, headers);
        Call("system/status");
    }

    internal string Service { get; }
    internal string Key { get; }
    internal string BasePath { get; }
    internal string Url { get; }

    internal JsonNode? Call(string route, JsonNode? payload = null, string? method = null, int timeout = 30) =>
        request(route, payload, method, timeout);

    internal void AddRoot(string path)
    {
        if (!Call("rootfolder").Items().Any(root => root.Text("path").TrimEnd('/') == path))
            Call("rootfolder", Json.Object(new { path }));
    }

    internal void AddIntegration(string route, string contract, string name, JsonObject fields, JsonObject options)
    {
        var existing = Call(route).Items().FirstOrDefault(item => Implementation(item, contract));
        if (existing is not null)
        {
            Console.WriteLine($"{route}: keeping existing {existing.Text("name")}");
            return;
        }

        var schema = Schema(route, contract);
        schema["name"] = name;
        schema.Merge(options);
        SetFields(schema, fields);
        Console.WriteLine($"{Service}: saving {name} ({route})");
        Call(route, schema, timeout: 90);
    }

    internal void EnableCompletedTorrentCleanup()
    {
        var clients = Call("downloadclient").Items()
            .Where(item => Implementation(item, "qbittorrent") && item.Flag("enable") &&
                item["fields"].Items().Any(f => f.Text("name").Equals("host", StringComparison.OrdinalIgnoreCase) &&
                    f.Text("value").Equals("qbittorrent", StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach (var client in clients.Where(item => !item.Flag("removeCompletedDownloads")))
        {
            client["removeCompletedDownloads"] = true;
            Call($"downloadclient/{client.Text("id")}", client, "PUT", 90);
        }
        if (clients.Length > 0 && Call("config/downloadclient")?["enableCompletedDownloadHandling"]?.GetValue<bool>() == false)
            Console.WriteLine($"{Service}: Completed Download Handling is disabled. Enable it for cleanup to run.");
    }

    internal void ConfigureLogin(string username, string password)
    {
        var config = Call("config/host")!.AsObject();
        if (config.Text("username").Length != 0 || config.Text("authenticationMethod") is not ("none" or "forms"))
            return;
        var started = Call("system/status").Text("startTime");
        config.Merge(Json.Object(new
        {
            authenticationMethod = "forms", authenticationRequired = "enabled", username, password,
            passwordConfirmation = password
        }));
        Call($"config/host/{config.Text("id")}", config, "PUT");
        Call("system/restart", method: "POST");
        MediaApi.WaitFor(() =>
        {
            var status = Call("system/status");
            if (status.Text("startTime") == started || status.Text("authentication") != "forms")
                throw new IOException("The service has not restarted with forms authentication yet.");
            return true;
        }, Service);
    }

    internal JsonObject Schema(string route, string contract) =>
        Call($"{route}/schema").Items().First(item => Implementation(item, contract));

    internal static bool Implementation(JsonObject value, string contract) =>
        value.Text("implementation").Equals(contract, StringComparison.OrdinalIgnoreCase);

    internal static bool SetFields(JsonObject provider, JsonObject values)
    {
        var fields = provider["fields"].Items().ToDictionary(item => item.Text("name"), StringComparer.OrdinalIgnoreCase);
        var missing = values.Select(pair => pair.Key).Where(name => !fields.ContainsKey(name)).ToArray();
        if (missing.Length != 0)
            throw new InvalidOperationException($"{provider.Text("implementation")} schema is missing fields: {string.Join(", ", missing)}");
        var changed = false;
        foreach (var (name, value) in values)
            if (!JsonNode.DeepEquals(fields[name]["value"], value))
            {
                fields[name]["value"] = value?.DeepClone();
                changed = true;
            }
        return changed;
    }

    internal void ConfigureRuTracker(string username, string password, bool fallback = false)
    {
        const string primaryLabel = "rutracker-byparr";
        const string fallbackLabel = "rutracker-flaresolverr";
        const string fallbackName = "RuTracker.org (FlareSolverr)";
        var label = fallback ? fallbackLabel : primaryLabel;
        var proxyName = fallback ? "FlareSolverr (RuTracker)" : "Byparr (RuTracker)";
        var host = fallback ? "http://flaresolverr:8191" : "http://byparr:8191";

        var tags = Call("tag").Items().ToDictionary(item => item.Text("label"), item => item["id"]!.GetValue<int>());
        var matches = Call("indexer").Items().Where(item => Implementation(item, "rutracker")).ToArray();
        var tagged = matches.Where(item => Tags(item).Contains(tags.GetValueOrDefault(label))).ToArray();
        var candidates = tagged.Length > 0 ? tagged : matches.Where(item => fallback
            ? item.Text("name").Equals(fallbackName, StringComparison.OrdinalIgnoreCase)
            : !item.Text("name").Equals(fallbackName, StringComparison.OrdinalIgnoreCase)
                && !Tags(item).Contains(tags.GetValueOrDefault(fallbackLabel))).ToArray();
        if (candidates.Length > 1)
            throw new InvalidOperationException($"Multiple RuTracker indexers match the {label} configuration.");
        var indexer = candidates.SingleOrDefault();
        var proxies = Call("indexerProxy").Items().ToArray();
        var proxy = proxies.FirstOrDefault(item => item.Text("name").Equals(proxyName, StringComparison.OrdinalIgnoreCase));
        if (proxy is not null && !Implementation(proxy, "flaresolverr"))
            throw new InvalidOperationException($"The {proxyName} name is already used by another proxy type.");
        var indexerTags = Tags(indexer);
        if (proxies.Any(item => item != proxy && Tags(item).Overlaps(indexerTags)))
            throw new InvalidOperationException("RuTracker already has another proxy tag. Remove it and rerun setup.");

        if (!tags.TryGetValue(label, out var tagId))
            tagId = Call("tag", Json.Object(new { label }))!["id"]!.GetValue<int>();
        if (proxies.Any(item => item != proxy && Tags(item).Contains(tagId)))
            throw new InvalidOperationException($"The {label} tag is already assigned to another proxy.");

        var newProxy = proxy is null;
        proxy ??= Schema("indexerProxy", "flaresolverr");
        var proxyTags = Tags(proxy);
        var proxyChanged = SetFields(proxy, Json.Object(new { host }));
        if (proxyTags.Add(tagId) || proxyChanged || newProxy)
        {
            proxy["name"] = proxyName;
            proxy["tags"] = System.Text.Json.JsonSerializer.SerializeToNode(proxyTags.Order());
            Call(newProxy ? "indexerProxy" : $"indexerProxy/{proxy.Text("id")}", proxy,
                newProxy ? "POST" : "PUT", 90);
        }

        var newIndexer = indexer is null;
        indexer ??= Schema("indexer", "rutracker");
        if (newIndexer)
        {
            SetIndexerDefaults(indexer, fallback ? fallbackName : "RuTracker.org", fallback ? 35 : 25);
        }
        var indexerChanged = SetFields(indexer, Json.Object(new { username, password }));
        if (indexerTags.Add(tagId) || indexerChanged || newIndexer || !indexer.Flag("enable"))
        {
            indexer["enable"] = true;
            indexer["tags"] = System.Text.Json.JsonSerializer.SerializeToNode(indexerTags.Order());
            Call(newIndexer ? "indexer" : $"indexer/{indexer.Text("id")}", indexer, newIndexer ? "POST" : "PUT", 120);
        }
        Console.WriteLine($"RuTracker: configured in Prowlarr with {proxyName}.");
    }

    internal void AddIndexer(string definitionName, int priority, JsonObject? fields = null, string implementation = "cardigann")
    {
        bool Matches(JsonObject item) => Implementation(item, implementation) &&
            (implementation != "cardigann" || item.Text("definitionName") == definitionName);

        if (Call("indexer").Items().Any(Matches))
            return;

        var indexer = Call("indexer/schema").Items().FirstOrDefault(Matches)
            ?? throw new InvalidOperationException($"Prowlarr does not provide the {definitionName} indexer definition.");
        if (fields is not null)
            SetFields(indexer, fields);
        SetIndexerDefaults(indexer, indexer.Text("name"), priority);
        Call("indexer", indexer, "POST", 120);
    }

    private void SetIndexerDefaults(JsonObject indexer, string name, int priority)
    {
        indexer["name"] = name;
        indexer["priority"] = priority;
        indexer["enable"] = true;
        indexer["appProfileId"] = Call("appProfile").Items().Min(item => item["id"]!.GetValue<int>());
    }

    private static HashSet<int> Tags(JsonObject? value) =>
        (value?["tags"]?.AsArray().Select(item => item!.GetValue<int>()) ?? []).ToHashSet();
}
