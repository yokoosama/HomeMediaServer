using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace HomeMediaServer.Server.Tests;

public sealed class MediaActivityTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("media-activity-");

    [Fact]
    public async Task ImportDelayClearsAndJellyfinConfirmsOnlyTheExactFile()
    {
        WriteConfig("radarr");
        WriteConfig("sonarr");
        var imported = false;
        var indexed = false;
        var ready = false;
        var created = false;
        var logins = 0;
        var logouts = 0;
        var creations = 0;
        using var http = new HttpClient(new FakeApi(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "jellyfin")
            {
                if (uri.AbsolutePath == "/System/Info/Public")
                    return Json(ready ? """{"StartupWizardCompleted":true}""" : """{"StartupWizardCompleted":false}""");
                if (uri.AbsolutePath == "/Users/AuthenticateByName")
                {
                    Assert.True(ready);
                    logins++;
                    return Json("""{"AccessToken":"private-admin-session"}""");
                }
                if (uri.AbsolutePath is "/Auth/Keys" or "/Sessions/Logout")
                {
                    Assert.Contains("Token=\"private-admin-session\"", request.Headers.GetValues("Authorization").Single());
                    if (uri.AbsolutePath == "/Sessions/Logout")
                    {
                        logouts++;
                        return new(HttpStatusCode.NoContent);
                    }
                    if (request.Method == HttpMethod.Post)
                    {
                        Assert.False(created);
                        Assert.Equal("?app=HomeMediaServer%20Dashboard", uri.Query);
                        created = true;
                        creations++;
                        return new(HttpStatusCode.NoContent);
                    }
                    return Json(created
                        ? """{"Items":[{"AppName":"HomeMediaServer Dashboard","IsActive":false,"AccessToken":"private-jellyfin-key"}]}"""
                        : """{"Items":[{"AppName":"Other integration","IsActive":true,"AccessToken":"private-other-key"}]}""");
                }
                Assert.Equal("/Items", uri.AbsolutePath);
                Assert.Contains("Token=\"private-jellyfin-key\"", request.Headers.GetValues("Authorization").Single());
                if (!created)
                    return new(HttpStatusCode.Unauthorized);
                return Json(indexed
                    ? """{"Items":[{"Path":"/library/movies/Movie/file.mkv"}]}"""
                    : """{"Items":[{"Path":"/library/movies/Other/file.mkv"}]}""");
            }
            Assert.Equal("private-arr-key", request.Headers.GetValues("X-Api-Key").Single());
            if (uri.Host == "sonarr")
                return new(HttpStatusCode.ServiceUnavailable);
            if (uri.AbsolutePath.EndsWith("/diskspace"))
                return Json("""
                    [{"path":"/","freeSpace":1,"totalSpace":2},
                     {"path":"/data","freeSpace":10,"totalSpace":20},
                     {"path":"/data/movies","freeSpace":100,"totalSpace":200}]
                    """);
            if (uri.AbsolutePath.EndsWith("/history"))
            {
                Assert.Contains("eventType=2", uri.Query);
                return Json(imported
                    ? """
                      {"records":[{"eventType":"downloadFolderImported","sourceTitle":"Movie release",
                      "date":"2026-12-30T12:00:00Z","data":{"ImportedPath":"/data/movies/Movie/file.mkv"}}]}
                      """
                    : """{"records":[]}""");
            }
            Assert.Contains("includeUnknownMovieItems=true", uri.Query);
            return Json(imported
                ? """{"totalRecords":0,"records":[]}"""
                : """
                  {"totalRecords":1,"records":[{"title":"Movie release","status":"completed",
                  "trackedDownloadState":"importPending","trackedDownloadStatus":"warning",
                  "errorMessage":"Manual import required","statusMessages":[{"title":"file.mkv",
                  "messages":["No files are eligible for import","See https://service.test/?apikey=secret"]}]}]}
                  """);
        }));
        using var activity = new MediaActivity(http, root.FullName, "admin", "", new(http, "admin", "private-password"));

        var delayed = await activity.Poll(default);
        var job = Assert.Single(delayed.Radarr.Queue.Data!.Items);
        Assert.Equal("importPending", job.ImportState);
        Assert.Equal("warning", job.Severity);
        Assert.Contains("Manual import required", job.Reasons);
        Assert.Contains("No files are eligible for import", job.Reasons);
        Assert.Contains("See [URL]", job.Reasons);
        Assert.Empty(delayed.Imports);
        Assert.Equal("unavailable", delayed.Sonarr.Queue.Status);
        Assert.Equal("unavailable", delayed.Sonarr.HistoryStatus);
        Assert.Equal("unconfigured", delayed.Qbittorrent.Status);
        Assert.Equal(new DiskSpace(100, 200), delayed.Disk["movies"].Data);
        Assert.Equal("unavailable", delayed.Disk["anime"].Status);

        Assert.Equal("unavailable", delayed.Jellyfin);
        Assert.Equal(0, logins);
        ready = true;
        imported = true;
        var importedOnly = await activity.Poll(default);
        Assert.Empty(importedOnly.Radarr.Queue.Data!.Items);
        Assert.False(Assert.Single(importedOnly.Imports).InJellyfin);

        indexed = true;
        var confirmed = await activity.Poll(default);
        Assert.True(Assert.Single(confirmed.Imports).InJellyfin);
        var responseBody = JsonSerializer.Serialize(confirmed);
        Assert.DoesNotContain("private-", responseBody);
        Assert.DoesNotContain("/library/movies", responseBody);
        Assert.Equal(1, logins);
        Assert.Equal(1, logouts);

        using var restarted = new MediaActivity(http, root.FullName, "admin", "", new(http, "admin", "private-password"));
        var afterRestart = await restarted.Poll(default);
        Assert.True(Assert.Single(afterRestart.Imports).InJellyfin);
        Assert.Equal(2, logins);
        Assert.Equal(2, logouts);
        Assert.Equal(1, creations);

        created = false; // Jellyfin has revoked the key since the previous poll.
        var afterRevocation = await restarted.Poll(default);
        Assert.Equal("unavailable", afterRevocation.Jellyfin);
        Assert.True(Assert.Single((await restarted.Poll(default)).Imports).InJellyfin);
        Assert.Equal(2, creations);
    }

    [Fact]
    public async Task TorrentProgressUsesTheAuthenticatedSessionAndDoesNotNeedArr()
    {
        var loggedIn = false;
        var loginCalls = 0;
        using var http = new HttpClient(new FakeApi(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login"))
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("http://qbittorrent:5080/", request.Headers.Referrer!.AbsoluteUri);
                loginCalls++;
                loggedIn = true;
                return new(HttpStatusCode.OK) { Content = new StringContent("Ok.") };
            }
            Assert.Equal("/api/v2/torrents/info", request.RequestUri.AbsolutePath);
            return loggedIn
                ? Json("""
                       [{"name":"Movie","progress":0.45,"state":"downloading","dlspeed":2048},
                        {"name":"Finished","progress":1,"state":"uploading","dlspeed":0}]
                       """)
                : new(HttpStatusCode.Forbidden);
        }));
        using var activity = new MediaActivity(http, root.FullName, "admin", "private-password", new(http, "admin", ""));

        var snapshot = await activity.Poll(default);
        Assert.Equal("online", snapshot.Qbittorrent.Status);
        Assert.Equal(new TorrentJob("Movie", 0.45, "downloading", 2048), Assert.Single(snapshot.Qbittorrent.Data!));
        Assert.Equal("unavailable", snapshot.Radarr.Queue.Status);
        Assert.Equal("unconfigured", snapshot.Jellyfin);

        await activity.Poll(default);
        Assert.Equal(1, loginCalls);
    }

    [Fact]
    public async Task UsesRootFolderFreeSpaceWhenDiskSpaceOmitsTheMediaMount()
    {
        WriteConfig("radarr");
        WriteConfig("sonarr");
        using var http = new HttpClient(new FakeApi(request =>
        {
            var uri = request.RequestUri!;
            return uri.AbsolutePath switch
            {
                "/api/v3/diskspace" when uri.Host == "radarr" => Json("""
                    [{"path":"/config","freeSpace":1,"totalSpace":2},
                     {"path":"/config/","freeSpace":1,"totalSpace":2}]
                    """),
                "/api/v3/diskspace" => Json("""
                    [{"path":"/data/tvshows","freeSpace":30,"totalSpace":50}]
                    """),
                "/api/v3/rootfolder" when uri.Host == "radarr" => Json("""
                    [{"path":"/data/movies/","accessible":true,"freeSpace":0},
                     {"path":"/unrelated","accessible":true,"freeSpace":100}]
                    """),
                "/api/v3/rootfolder" => Json("""
                    [{"path":"/data/tvshows","accessible":true,"freeSpace":20},
                     {"path":"/data/anime","accessible":false,"freeSpace":40}]
                    """),
                _ => new(HttpStatusCode.ServiceUnavailable)
            };
        }));
        using var activity = new MediaActivity(http, root.FullName, "admin", "", new(http, "admin", ""));

        var snapshot = await activity.Poll(default);

        Assert.Equal(new DiskSpace(0, null), snapshot.Disk["movies"].Data);
        Assert.Equal(new DiskSpace(30, 50), snapshot.Disk["tvshows"].Data);
        Assert.Equal("unavailable", snapshot.Disk["anime"].Status);
    }

    [Fact]
    public async Task EpisodesJoinByDownloadIdAndSeasonWithoutGuessingFromNames()
    {
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        const string series = """{"title":"Example","titleSlug":"example","tvdbId":123,"seriesType":"anime"}""";
        WriteConfig("sonarr");
        var seerr = Directory.CreateDirectory(Path.Combine(root.FullName, "seerr"));
        File.WriteAllText(Path.Combine(seerr.FullName, "settings.json"), """{"main":{"apiKey":"test-seerr-key"}}""");
        using var http = new HttpClient(new FakeApi(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "jellyseerr")
            {
                Assert.Equal("test-seerr-key", request.Headers.GetValues("X-Api-Key").Single());
                return Json("""{"results":[{"type":"tv","status":2,"media":{"tvdbId":123},"seasons":[{"seasonNumber":1}]}]}""");
            }
            if (uri.Host == "qbittorrent")
                return Json($$"""
                    [{"hash":"{{hash}}","name":"Example pack","progress":0.64,"state":"downloading","dlspeed":7600000}]
                    """);
            if (uri.AbsolutePath == "/api/v3/queue")
            {
                Assert.Contains("includeEpisode=true", uri.Query);
                return Json($$"""
                    {"totalRecords":3,"records":[
                      {"series":{{series}},"episode":{"id":1,"seasonNumber":1,"episodeNumber":1},
                       "downloadId":"{{hash.ToUpperInvariant()}}","status":"downloading"},
                      {"series":{{series}},"episode":{"id":2,"seasonNumber":1,"episodeNumber":2},
                       "downloadId":"{{hash}}","status":"downloading"},
                      {"series":{{series}},"episode":{"id":3,"seasonNumber":2,"episodeNumber":1},
                       "title":"Example pack","trackedDownloadStatus":"warning","trackedDownloadState":"importPending",
                       "errorMessage":"No files eligible for import"}
                    ]}
                    """);
            }
            if (uri.AbsolutePath == "/api/v3/wanted/missing")
                return Json($$"""{"records":[{"id":1,"seasonNumber":1,"episodeNumber":1,"series":{{series}}}]}""");
            if (uri.AbsolutePath == "/api/v3/calendar")
                return Json($$"""[{"id":4,"seasonNumber":2,"episodeNumber":2,"series":{{series}},"airDateUtc":"2099-01-01T00:00:00Z"}]""");
            if (uri.AbsolutePath == "/api/v3/history")
                return Json("""{"records":[]}""");
            return new(HttpStatusCode.ServiceUnavailable);
        }));
        using var activity = new MediaActivity(http, root.FullName, "admin", "test-password", new(http, "admin", ""));

        var snapshot = await activity.Poll(default);

        Assert.False(snapshot.EpisodeCoverageIncomplete);
        Assert.Collection(snapshot.Episodes,
            first =>
            {
                Assert.Equal("approved", first.Request);
                Assert.Equal(hash, first.TorrentHash);
                Assert.Equal(7_600_000, first.Torrent!.Speed);
                Assert.True(first.SharedDownload);
            },
            second => Assert.True(second.SharedDownload),
            third =>
            {
                Assert.Equal("issue", third.State);
                Assert.NotEqual("approved", third.Request);
                Assert.Null(third.Torrent);
                Assert.Single(third.Reasons);
            },
            upcoming => Assert.Equal("waiting", upcoming.State));
        Assert.DoesNotContain("test-seerr-key", JsonSerializer.Serialize(snapshot));
    }

    public void Dispose() => root.Delete(recursive: true);

    private void WriteConfig(string service)
    {
        var path = Directory.CreateDirectory(Path.Combine(root.FullName, service)).FullName;
        File.WriteAllText(Path.Combine(path, "config.xml"), "<Config><ApiKey>private-arr-key</ApiKey></Config>");
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeApi(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
