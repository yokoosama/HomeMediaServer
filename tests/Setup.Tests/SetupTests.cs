using System.Net;
using System.Text.Json.Nodes;
using HomeMediaServer.Setup;
using Xunit;

namespace HomeMediaServer.Setup.Tests;

public sealed class SetupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("media-setup-").FullName;

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public void SeerrErrorsDoNotStopSetup(HttpStatusCode status)
    {
        var called = false;
        SetupWorkflow.ConfigureConnections(() => ("server", ["Movies"]), jellyfin =>
        {
            Assert.Equal("server", jellyfin!.Value.Id);
            called = true;
            throw new HttpRequestException("Test failure.", null, status);
        });
        Assert.True(called);
    }

    [Fact]
    public void JellyfinFailureIsFatalBeforeSeerr()
    {
        Assert.Throws<InvalidOperationException>(() => SetupWorkflow.ConfigureConnections(
            () => throw new InvalidOperationException("Jellyfin failed."),
            _ => throw new Exception("Seerr must not run")));
    }

    [Fact]
    public void InstallingEnhancedAsksForRestartWithoutPollingPlugins()
    {
        var routes = new List<string>();
        JsonNode? Send(string route, JsonNode? payload = null, string? method = null, int timeout = 30)
        {
            routes.Add(route);
            return route switch
            {
                "Plugins" or "Repositories" => new JsonArray(),
                _ => null
            };
        }
        var result = Seerr.ApplyEnhanced(Send, [], "https://example.test/manifest.json", "fake", install: true);
        Assert.Equal(10, result);
        Assert.Single(routes, route => route == "Plugins");
        Assert.Contains(routes, route => route.StartsWith("Packages/Installed/Jellyfin%20Enhanced?", StringComparison.Ordinal));
    }

    [Fact]
    public void EnhancedRecognizesThePluginAfterRestartAndKeepsItsPropertyCasing()
    {
        JsonObject config = new() { ["JellyseerrAPIKey"] = "previous", ["EnableSeerr"] = false };
        JsonNode? Send(string route, JsonNode? payload = null, string? method = null, int timeout = 30)
        {
            if (route == "Plugins")
                return JsonNode.Parse("""[{"Id":"f69e946a4b3c4e9a8f0a8d7c1b2c4d9b","Status":"Active"}]""");
            Assert.EndsWith("/Configuration", route);
            if (payload is not null)
                config = payload.DeepClone().AsObject();
            return config.DeepClone();
        }

        Assert.Equal(0, Seerr.ApplyEnhanced(Send, new JsonObject { ["settings"] = new JsonObject { ["EnableSeerr"] = true } },
            "https://example.test/manifest.json", "new", install: false));
        Assert.Equal("new", config.Text("JellyseerrAPIKey"));
        Assert.Null(config["JellyseerrApiKey"]);
        Assert.True(config.Flag("EnableSeerr"));
    }

    [Fact]
    public void BackupReturnsTheArchivePathAndClosesTheAdminSession()
    {
        var routes = new List<string>();
        using var http = MediaApi.NewClient(new Handler(request =>
        {
            var route = request.RequestUri!.AbsolutePath;
            routes.Add(route);
            return route switch
            {
                "/System/Info/Public" => """{"Id":"server","StartupWizardCompleted":true}""",
                "/Users/AuthenticateByName" => """{"User":{"Policy":{"IsAdministrator":true}},"AccessToken":"token"}""",
                "/Backup/Create" => BackupResponse(request),
                "/Sessions/Logout" => "",
                _ => throw new InvalidOperationException(route)
            };
        }));
        var jellyfin = new Jellyfin(new MediaApi(http), key => key == "JELLYFIN_ADMIN_PASSWORD" ? "fake-password" : "admin", root);
        Assert.Equal("/config/data/data/backups/jellyfin-backup-20260102030405.zip", jellyfin.Backup());
        Assert.Equal("/Sessions/Logout", routes.Last());
    }

    [Fact]
    public void RestoreRejectsPathsBeforeCallingTheServer()
    {
        using var http = MediaApi.NewClient(new Handler(_ => throw new Exception("No request expected.")));
        var jellyfin = new Jellyfin(new MediaApi(http), _ => "fixture", root);
        Assert.Throws<InvalidOperationException>(() => jellyfin.Restore("../jellyfin-backup-20260102030405.zip"));
    }

    [Fact]
    public void ArrUsesTheConfiguredApiBaseAndAddsOnlyMissingRoots()
    {
        var config = Directory.CreateDirectory(Path.Combine(root, "radarr"));
        File.WriteAllText(Path.Combine(config.FullName, "config.xml"),
            "<Config><ApiKey>fixture-key</ApiKey><UrlBase>/media/</UrlBase></Config>");
        var added = new List<string>();
        using var http = MediaApi.NewClient(new Handler(request =>
        {
            Assert.Equal("radarr", request.RequestUri!.Host);
            Assert.Equal("fixture-key", request.Headers.GetValues("X-Api-Key").Single());
            return (request.Method.Method, request.RequestUri.AbsolutePath) switch
            {
                ("GET", "/media/api/v3/system/status") => "{}",
                ("GET", "/media/api/v3/rootfolder") => """[{"path":"/data/movies/"}]""",
                ("POST", "/media/api/v3/rootfolder") => AddRoot(request),
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
            };
        }));

        var arr = new Arr(new MediaApi(http), root, "radarr", 7878, "v3");
        arr.AddRoot("/data/movies");
        arr.AddRoot("/data/anime");
        Assert.Equal("/data/anime", Assert.Single(added));

        string AddRoot(HttpRequestMessage request)
        {
            added.Add(JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).Text("path"));
            return "{}";
        }
    }

    [Fact]
    public void ProviderUpdatesExistingFieldsWithoutLosingUnrelatedSettings()
    {
        var provider = JsonNode.Parse("""{"fields":[{"name":"Host","value":"old"},{"name":"Port","value":12}]}""")!.AsObject();
        Assert.True(Arr.SetFields(provider, Json.Object(new { host = "qbittorrent" })));
        Assert.False(Arr.SetFields(provider, Json.Object(new { host = "qbittorrent" })));
        Assert.Equal(12, provider["fields"]![1]!["value"]!.GetValue<int>());
    }

    [Fact]
    public void TorrentSetupRotatesTemporaryPasswordAndChecksThePermanentPassword()
    {
        const string permanent = "permanent-test-password";
        const string temporary = "temporary-test-password";
        var password = temporary;
        var logins = new List<string>();
        var sessions = 0;
        string Send(string route, Dictionary<string, string>? form)
        {
            switch (route)
            {
                case "auth/login":
                    var attempt = form!["password"];
                    logins.Add(attempt);
                    return attempt == password ? "Ok." : "Fails.";
                case "app/preferences":
                    return """{"save_path":"/old","temp_path_enabled":true,"temp_path":"/incomplete"}""";
                case "app/setPreferences":
                    var changes = JsonNode.Parse(form!["json"])!;
                    Assert.Equal("/data/torrents", changes.Text("save_path"));
                    Assert.Equal("/data/torrents", changes.Text("temp_path"));
                    password = changes.Text("web_ui_password");
                    return "";
                default:
                    throw new InvalidOperationException(route);
            }
        }

        QBittorrent.Configure("admin", permanent, temporary, Send, () => sessions++);
        Assert.Equal([permanent, temporary, permanent], logins);
        Assert.Equal(logins.Count, sessions);
    }

    [Fact]
    public void TorrentSetupRefusesToRelocateExistingDownloads()
    {
        string Send(string route, Dictionary<string, string>? _) => route switch
        {
            "auth/login" => "Ok.",
            "app/preferences" => """{"save_path":"/old","save_path_changed_tmm_enabled":true}""",
            "torrents/info" => """[{"hash":"fixture"}]""",
            _ => throw new Exception($"Unexpected request {route}.")
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            QBittorrent.Configure("admin", "fixture-password", "", Send, () => { }));
        Assert.Contains("would relocate existing jobs", error.Message);
    }

    private static string BackupResponse(HttpRequestMessage request)
    {
        Assert.Contains("Token=\"token\"", request.Headers.GetValues("Authorization").Single());
        var json = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
        Assert.True(json.Flag("Database"));
        Assert.False(json.Flag("Metadata"));
        return """{"Path":"/config/data/data/backups/jellyfin-backup-20260102030405.zip"}""";
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class Handler(Func<HttpRequestMessage, string> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(send(request)) });
    }
}
