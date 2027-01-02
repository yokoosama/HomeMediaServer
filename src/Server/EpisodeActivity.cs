using System.Text.Json;

internal sealed record EpisodeIdentity(int Id, string Series, string? Slug, int TvdbId, bool Anime,
    int Season, int Number, string? Title, DateTimeOffset? AirDate);
internal sealed record EpisodeActivity(int Id, string Series, string? Slug, bool Anime, int Season,
    int Number, string? Title, DateTimeOffset? AirDate, string Request, string State,
    string TorrentStatus, TorrentJob? Torrent, string? TorrentHash, bool SharedDownload, string? QueueStatus, string? ImportState,
    string[] Reasons, string Jellyfin);

internal sealed partial class MediaActivity
{
    internal static EpisodeIdentity? ReadEpisode(JsonElement record)
    {
        if (!record.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Object)
            return null;
        var episode = record.TryGetProperty("episode", out var nested) ? nested : record;
        if (Number(episode, "id") is not > 0 || Number(episode, "seasonNumber") is not int season ||
            Number(episode, "episodeNumber") is not int number || Field(series, "title") is not { Length: > 0 } title)
            return null;

        var airDate = DateTimeOffset.TryParse(Field(episode, "airDateUtc"), out var date) ? date : (DateTimeOffset?)null;
        return new(Number(episode, "id")!.Value, title, Field(series, "titleSlug"), Number(series, "tvdbId") ?? 0,
            Field(series, "seriesType") == "anime", season, number, Field(episode, "title"), airDate);
    }

    private static int? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private Task<Source<EpisodeIdentity[]>> ReadWaiting(string address, string key, CancellationToken token) =>
        Read(async () =>
        {
            var response = await Get(address +
                "/wanted/missing?page=1&pageSize=20&sortKey=episodes.airDateUtc&sortDirection=descending&includeSeries=true",
                "X-Api-Key", key, token);
            return response.GetProperty("records").EnumerateArray().Select(ReadEpisode).OfType<EpisodeIdentity>().ToArray();
        }, token);

    private Task<Source<EpisodeIdentity[]>> ReadUpcoming(string address, string key, CancellationToken token) =>
        Read(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var response = await Get(FormattableString.Invariant(
                $"{address}/calendar?start={now:yyyy-MM-dd}&end={now.AddDays(14):yyyy-MM-dd}&includeSeries=true"),
                "X-Api-Key", key, token);
            return response.EnumerateArray()
                .Where(record => !record.TryGetProperty("hasFile", out var hasFile) || hasFile.ValueKind != JsonValueKind.True)
                .Select(ReadEpisode).OfType<EpisodeIdentity>()
                .Where(episode => episode.AirDate > now).OrderBy(episode => episode.AirDate).Take(20).ToArray();
        }, token);

    private Task<Source<HashSet<(int Tvdb, int Season)>>> ReadSeerr(CancellationToken token) =>
        Read(async () =>
        {
            var path = Path.Combine(configRoot, "seerr", "settings.json");
            var matches = new HashSet<(int, int)>();
            if (!File.Exists(path))
                throw new IOException("Seerr configuration unavailable.");

            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
            if (Field(config.RootElement.GetProperty("main"), "apiKey") is not { Length: > 0 } key)
                throw new JsonException("Seerr API is not configured.");

            var response = await Get("http://jellyseerr:5055/api/v1/request?take=50&skip=0&sort=added&mediaType=tv",
                "X-Api-Key", key, token);
            foreach (var request in response.GetProperty("results").EnumerateArray())
            {
                if (Field(request, "type") != "tv" || Number(request, "status") != 2 ||
                    !request.TryGetProperty("media", out var media) || Number(media, "tvdbId") is not int tvdb || tvdb <= 0 ||
                    !request.TryGetProperty("seasons", out var seasons) || seasons.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var season in seasons.EnumerateArray())
                    if (Number(season, "seasonNumber") is int number)
                        matches.Add((tvdb, number));
            }
            return matches;
        }, token);

    internal static EpisodeActivity[] BuildEpisodes(ArrActivity sonarr, Source<TorrentJob[]> torrents,
        Source<HashSet<string>> jellyfin, Source<HashSet<(int Tvdb, int Season)>> requests)
    {
        var queue = (sonarr.Queue.Data?.Items ?? []).Where(item => item.Episode is not null).ToArray();
        var history = (sonarr.History.Data ?? []).Where(item => item.Episode is not null).ToArray();
        var waiting = (sonarr.Waiting?.Data ?? []).Concat(sonarr.Upcoming?.Data ?? []);
        var missingEpisodeIds = (sonarr.Waiting?.Data ?? []).Select(item => item.Id).ToHashSet();
        var byHash = (torrents.Data ?? []).Where(item => !string.IsNullOrEmpty(item.Hash))
            .ToLookup(item => item.Hash, StringComparer.OrdinalIgnoreCase);
        var shared = queue.Select(item => (item.DownloadId, item.Episode))
            .Concat(history.Select(item => (item.DownloadId, item.Episode)))
            .Where(item => !string.IsNullOrEmpty(item.DownloadId))
            .ToLookup(item => item.DownloadId, StringComparer.OrdinalIgnoreCase);
        var queuesByEpisode = queue.ToLookup(item => item.Episode!.Id);
        var importsByEpisode = history.ToLookup(item => item.Episode!.Id);
        return queue.Select(item => item.Episode!).Concat(history.Select(item => item.Episode!)).Concat(waiting)
            .DistinctBy(episode => episode.Id).Select(episode =>
            {
                var job = queuesByEpisode[episode.Id].FirstOrDefault();
                var imported = missingEpisodeIds.Contains(episode.Id) ? null : importsByEpisode[episode.Id].FirstOrDefault();
                var downloadId = job is not null ? job.DownloadId : imported?.DownloadId;
                var torrent = downloadId is { Length: > 0 } ? byHash[downloadId].FirstOrDefault() : null;
                var torrentHash = torrent?.Hash is { Length: 40 or 64 } hash && hash.All(Uri.IsHexDigit) ? hash : null;
                var issue = job?.Severity is "warning" or "error" ||
                    job?.Status is "warning" or "error" or "failed" || job?.ImportState is "importFailed" or "failedPending";
                var available = imported?.LibraryPath is { } path && jellyfin.Data?.Contains(path) == true;
                var state = issue ? "issue" : job is not null ? "active" : available ? "done" : imported is not null ? "imported" : "waiting";
                return new EpisodeActivity(episode.Id, episode.Series, episode.Slug, episode.Anime, episode.Season,
                    episode.Number, episode.Title, episode.AirDate,
                    requests.Data?.Contains((episode.TvdbId, episode.Season)) == true ? "approved" : requests.Status,
                    state, torrents.Status, torrent, torrentHash,
                    torrent is not null && shared[torrent.Hash].Select(item => item.Episode!.Id).Distinct().Skip(1).Any(),
                    job?.Status, job?.ImportState, job?.Reasons ?? [],
                    available ? "available" : jellyfin.Status != "online" || (imported is not null && imported.LibraryPath is null)
                        ? "unknown" : imported is not null ? "unconfirmed" : "pending");
            }).ToArray();
    }
}
