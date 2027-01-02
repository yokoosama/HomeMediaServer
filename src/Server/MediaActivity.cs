using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal sealed record Source<T>(string Status, T? Data = default);
internal sealed record ImportJob(string Title, string? Status, string? ImportState, string? Severity, string[] Reasons, [property: JsonIgnore] EpisodeIdentity? Episode = null,
    [property: JsonIgnore] string? DownloadId = null);
internal sealed record ImportQueue(int Total, ImportJob[] Items);
internal sealed record ImportFile(string Title, DateTimeOffset Date, string? LibraryPath, EpisodeIdentity? Episode = null, string? DownloadId = null);
internal sealed record ArrActivity(Source<ImportQueue> Queue, Source<ImportFile[]> History, Source<Dictionary<string, DiskSpace>> Disk,
    Source<EpisodeIdentity[]>? Waiting = null, Source<EpisodeIdentity[]>? Upcoming = null);
internal sealed record ArrStatus(Source<ImportQueue> Queue, string HistoryStatus);
internal sealed record RecentImport(string Service, string Title, DateTimeOffset Date, bool InJellyfin);
internal sealed record TorrentJob(string Name, double Progress, string? State, long Speed, [property: JsonIgnore] string? Hash = null);
internal sealed record DiskSpace(long FreeBytes, long? TotalBytes);
internal sealed record MediaSnapshot(DateTimeOffset CheckedAt, ArrStatus Radarr, ArrStatus Sonarr,
    Source<TorrentJob[]> Qbittorrent, string Jellyfin, RecentImport[] Imports, Dictionary<string, Source<DiskSpace>> Disk,
    EpisodeActivity[] Episodes, bool EpisodeCoverageIncomplete);

internal sealed partial class MediaActivity(HttpClient http, string configRoot,
    string torrentUser, string torrentPassword, JellyfinDashboard jellyfinDashboard) : BackgroundService
{
    private static readonly Uri TorrentUrl = new("http://qbittorrent:5080");
    private static readonly string[] Libraries = ["movies", "tvshows", "anime"];
    private MediaSnapshot? snapshot;
    private DateTimeOffset nextTorrentLogin;

    internal MediaSnapshot? Snapshot => Volatile.Read(ref snapshot);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            Volatile.Write(ref snapshot, await Poll(stoppingToken));
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<MediaSnapshot> Poll(CancellationToken token)
    {
        var radarrTask = ReadArr("radarr", 7878, "includeUnknownMovieItems", 2, token);
        var sonarrTask = ReadArr("sonarr", 8989, "includeUnknownSeriesItems", 3, token);
        var torrentTask = ReadTorrents(token);
        var libraryTask = ReadJellyfin(token);
        var requestsTask = ReadSeerr(token);

        var radarr = await radarrTask;
        var sonarr = await sonarrTask;
        var jellyfin = await libraryTask;
        var disk = Libraries.ToDictionary(folder => folder,
            folder => FindDisk(folder == "movies" ? radarr.Disk.Data : sonarr.Disk.Data, "/data/" + folder));
        var imports = new[] { (Name: "Radarr", Activity: radarr), (Name: "Sonarr", Activity: sonarr) }
            .SelectMany(service => (service.Activity.History.Data ?? []).Select(file =>
                new RecentImport(service.Name, file.Title, file.Date,
                    file.LibraryPath is not null && jellyfin.Data?.Contains(file.LibraryPath) == true)))
            .OrderByDescending(file => file.Date).ToArray();

        var torrents = await torrentTask;
        var requests = await requestsTask;
        var episodes = BuildEpisodes(sonarr, torrents, jellyfin, requests);
        // History paths are only used internally for matching.
        return new(DateTimeOffset.UtcNow, new(radarr.Queue, radarr.History.Status),
            new(sonarr.Queue, sonarr.History.Status), new(torrents.Status, torrents.Data?.Where(item => item.Progress < 1).ToArray()),
            jellyfin.Status, imports, disk, episodes,
            new[] { sonarr.Queue.Status, sonarr.History.Status, sonarr.Waiting?.Status, sonarr.Upcoming?.Status }
                .Any(status => status != "online"));
    }

    private async Task<ArrActivity> ReadArr(string name, int port, string includeUnknown, int importEvent,
        CancellationToken token)
    {
        string? key;
        try
        {
            key = (string?)XDocument.Load(Path.Combine(configRoot, name, "config.xml")).Root?.Element("ApiKey");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            key = null;
        }
        if (string.IsNullOrWhiteSpace(key))
            return new(new("unavailable"), new("unavailable"), new("unavailable"));

        var isSonarr = name == "sonarr";
        var episodeFields = isSonarr ? "&includeSeries=true&includeEpisode=true" : "";
        var address = $"http://{name}:{port}/api/v3";
        var queue = Read<ImportQueue>(async () =>
        {
            var items = new List<ImportJob>();
            var total = 0;
            for (var page = 1; page <= 4; page++)
            {
                var response = await Get($"{address}/queue?page={page}&pageSize=50&{includeUnknown}=true{episodeFields}",
                    "X-Api-Key", key, token);
                total = response.GetProperty("totalRecords").GetInt32();
                var records = response.GetProperty("records");
                items.AddRange(records.EnumerateArray().Select(ParseQueueItem));
                if (items.Count >= total || records.GetArrayLength() < 50)
                    break;
            }
            return new(total, items.ToArray());
        }, token);
        var history = Read(async () =>
        {
            var response = await Get(
                $"{address}/history?page=1&pageSize=10&sortKey=date&sortDirection=descending&eventType={importEvent}{episodeFields}",
                "X-Api-Key", key, token);
            return response.GetProperty("records").EnumerateArray()
                .Where(record => Field(record, "eventType") == "downloadFolderImported")
                .Select(record => new ImportFile(Field(record, "sourceTitle") ?? "Импортированный файл",
                    record.GetProperty("date").GetDateTimeOffset(),
                    record.TryGetProperty("data", out var data)
                        ? MapLibraryPath(Field(data, "importedPath") ?? Field(data, "ImportedPath"))
                        : null, isSonarr ? ReadEpisode(record) : null, Field(record, "downloadId")))
                .ToArray();
        }, token);
        var disk = ReadDisks(address, key, name == "radarr" ? ["movies"] : ["tvshows", "anime"], token);
        var waiting = isSonarr ? ReadWaiting(address, key, token) : null;
        var upcoming = isSonarr ? ReadUpcoming(address, key, token) : null;
        return new(await queue, await history, await disk, waiting is null ? null : await waiting,
            upcoming is null ? null : await upcoming);
    }

    private async Task<Source<Dictionary<string, DiskSpace>>> ReadDisks(string address, string key,
        string[] folders, CancellationToken token)
    {
        var mounts = await Read(async () =>
        {
            var response = await Get($"{address}/diskspace", "X-Api-Key", key, token);
            return ParseDisks(response, requireTotal: true);
        }, token);
        var disks = mounts.Data ?? new(StringComparer.Ordinal);
        var missing = folders.Select(folder => "/data/" + folder)
            .Where(path => FindDisk(disks, path).Data is null).ToArray();
        if (missing.Length == 0)
            return mounts;

        var roots = await Read(async () =>
        {
            var response = await Get($"{address}/rootfolder", "X-Api-Key", key, token);
            return ParseDisks(response, requireTotal: false);
        }, token);
        if (roots.Data is not { } rootDisks)
            return mounts;

        foreach (var path in missing)
            if (rootDisks.TryGetValue(path, out var disk))
                disks[path] = disk;
        return new("online", disks);
    }

    private static Dictionary<string, DiskSpace> ParseDisks(JsonElement response, bool requireTotal)
    {
        var disks = new Dictionary<string, DiskSpace>(StringComparer.Ordinal);
        foreach (var entry in response.EnumerateArray())
        {
            if (Field(entry, "path") is not { Length: > 0 } path ||
                !entry.TryGetProperty("freeSpace", out var free) || free.ValueKind != JsonValueKind.Number ||
                !free.TryGetInt64(out var freeBytes) || freeBytes < 0 ||
                entry.TryGetProperty("accessible", out var accessible) && accessible.ValueKind == JsonValueKind.False)
                continue;

            long? totalBytes = entry.TryGetProperty("totalSpace", out var total) &&
                total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var size) && size > 0 ? size : null;
            if (!requireTotal || totalBytes is not null)
                disks.TryAdd(path.TrimEnd('/'), new(freeBytes, totalBytes));
        }
        return disks;
    }

    internal static ImportJob ParseQueueItem(JsonElement record)
    {
        var reasons = new List<string>();
        AddReason(Field(record, "errorMessage"));
        if (record.TryGetProperty("statusMessages", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                AddReason(Field(group, "title"));
                if (group.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                    foreach (var message in messages.EnumerateArray())
                        AddReason(message.GetString());
            }
        }
        return new(Field(record, "title") ?? "Загрузка", Field(record, "status"), Field(record, "trackedDownloadState"),
            Field(record, "trackedDownloadStatus"), reasons.Distinct().ToArray(), ReadEpisode(record), Field(record, "downloadId"));

        void AddReason(string? reason)
        {
            if (!string.IsNullOrWhiteSpace(reason))
                reasons.Add(Regex.Replace(reason, @"https?://[^\s]+", "[URL]", RegexOptions.IgnoreCase));
        }
    }

    private static string? MapLibraryPath(string? path)
    {
        if (path is null)
            return null;
        foreach (var folder in Libraries)
        {
            var prefix = $"/data/{folder}/";
            if (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length &&
                !path.Split('/').Any(part => part is "." or ".."))
                return "/library/" + path["/data/".Length..];
        }
        return null;
    }

    private Task<Source<HashSet<string>>> ReadJellyfin(CancellationToken token) =>
        jellyfinDashboard.Configured
            ? Read(() => jellyfinDashboard.ReadPaths(token), token)
            : Task.FromResult(new Source<HashSet<string>>("unconfigured"));

    private Task<Source<TorrentJob[]>> ReadTorrents(CancellationToken token) =>
        string.IsNullOrEmpty(torrentPassword)
            ? Task.FromResult(new Source<TorrentJob[]>("unconfigured"))
            : Read(async () =>
            {
                const string route = "http://qbittorrent:5080/api/v2/torrents/info";
                using var first = await http.GetAsync(route, token);
                if (first.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                    return await ParseTorrents(first, token);

                if (DateTimeOffset.UtcNow < nextTorrentLogin)
                    throw new HttpRequestException("qBittorrent login is cooling down.");

                nextTorrentLogin = DateTimeOffset.UtcNow.AddMinutes(5);
                using var login = new HttpRequestMessage(HttpMethod.Post, new Uri(TorrentUrl, "/api/v2/auth/login"));
                login.Headers.Referrer = TorrentUrl;
                login.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = torrentUser, ["password"] = torrentPassword
                });
                using var response = await http.SendAsync(login, token);
                response.EnsureSuccessStatusCode();
                if ((await response.Content.ReadAsStringAsync(token)).Trim() is not ("" or "Ok."))
                    throw new HttpRequestException("qBittorrent refused the login.");

                using var retry = await http.GetAsync(route, token);
                var result = await ParseTorrents(retry, token);
                nextTorrentLogin = default;
                return result;
            }, token);

    private static async Task<TorrentJob[]> ParseTorrents(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return data.EnumerateArray().Select(item => new TorrentJob(Field(item, "name") ?? "Загрузка",
            Math.Clamp(item.GetProperty("progress").GetDouble(), 0, 1),
            Field(item, "state"), item.GetProperty("dlspeed").GetInt64(), Field(item, "hash"))).ToArray();
    }

    private static Source<DiskSpace> FindDisk(Dictionary<string, DiskSpace>? disks, string path)
    {
        // Only use entries under /data. The container's root filesystem is unrelated.
        for (var candidate = path; candidate.StartsWith("/data", StringComparison.Ordinal);
             candidate = candidate[..candidate.LastIndexOf('/')])
        {
            if (disks?.TryGetValue(candidate, out var disk) == true)
                return new("online", disk);
        }
        return new("unavailable");
    }

    private async Task<JsonElement> Get(string url, string header, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(header, key);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    private static string? Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static async Task<Source<T>> Read<T>(Func<Task<T>> read, CancellationToken token)
    {
        try
        {
            return new("online", await read());
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or JsonException or InvalidOperationException or
                KeyNotFoundException or FormatException or IOException or OperationCanceledException)
        {
            return new("unavailable");
        }
    }
}
