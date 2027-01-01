using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddJsonConsole(options =>
{
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
});
builder.Logging.AddFilter("System.Net.Http.HttpClient.media-activity", LogLevel.Warning);
builder.WebHost.UseUrls("http://0.0.0.0:8090");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 4096);
builder.Services.AddHttpClient("media-activity", client => client.Timeout = TimeSpan.FromSeconds(4))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    });
builder.Services.AddHttpClient<DashboardLogs>(client =>
{
    client.BaseAddress = new Uri("http://loki:3100");
    client.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseProxy = false
});
builder.Logging.AddFilter("System.Net.Http.HttpClient.DashboardLogs", LogLevel.Warning);
builder.Services.AddSingleton(services => new MediaActivity(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("media-activity"),
    "/media-config",
    builder.Configuration["QBITTORRENT_USER"] ?? "admin",
    builder.Configuration["QBITTORRENT_PASSWORD"] ?? "",
    new JellyfinDashboard(services.GetRequiredService<IHttpClientFactory>().CreateClient("media-activity"),
        builder.Configuration["JELLYFIN_ADMIN_USER"] ?? "admin",
        builder.Configuration["JELLYFIN_ADMIN_PASSWORD"] ?? "")));
builder.Services.AddHostedService(services => services.GetRequiredService<MediaActivity>());
var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next();
});
var queue = Environment.GetEnvironmentVariable("MEDIA_QUEUE") ?? "/queue";
var trustLan = bool.TryParse(Environment.GetEnvironmentVariable("DASHBOARD_TRUST_LAN"), out var configuredTrust) &&
    configuredTrust;
var password = trustLan ? null : QueueProtocol.LoadPassword(queue, Environment.GetEnvironmentVariable("UPDATER_PASSWORD"));
var requestFile = Path.Combine(queue, "request");

app.MapGet("/api/media-activity", (MediaActivity activity) =>
    activity.Snapshot is { } snapshot ? Results.Json(snapshot) : Results.StatusCode(503));
app.MapPost("/api/logs", async (HttpRequest http, LogRequest request, DashboardLogs logs, CancellationToken cancellationToken) =>
{
    if (trustLan && !QueueProtocol.AllowsDashboardOrigin(http))
        return Error(403, "Открой логи с локального дашборда сервера.");
    if (!trustLan && !HasPassword(request.Password))
        return Error(403, "Неверный пароль обслуживания.");
    if (!request.IsValid())
        return Error(400, "Проверь параметры поиска.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(15));
    try
    {
        return Results.Json(await logs.ReadAsync(request, timeout.Token));
    }
    catch (Exception error) when (error is HttpRequestException or JsonException or TimeoutException ||
        error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
        return Error(503, "Не удалось получить логи. Попробуй ещё раз или открой Grafana.");
    }
});
app.MapGet("/api/update", () =>
{
    var status = Status();
    status["trustLan"] = trustLan;
    return Results.Json(status);
});
app.MapPost("/api/update", async (HttpRequest request) =>
{
    JsonObject body;
    try
    {
        if (!request.HasJsonContentType() || request.ContentLength is not (>= 1 and <= 4096))
            return Error(400, "Не удалось прочитать запрос.");
        body = (await JsonNode.ParseAsync(request.Body))!.AsObject();
        var requestedAction = body["action"]?.GetValue<string>();
        var action = requestedAction ?? "update";
        if (action is not ("update" or "export" or "backup" or "list-backups" or "restore"))
            return Error(400, "Не удалось прочитать запрос.");
        var supplied = body["password"]?.GetValue<string>();
        if (trustLan || requestedAction == "update" && supplied is null)
        {
            if (requestedAction is null || !QueueProtocol.AllowsDashboardOrigin(request))
                return Error(403, "Открой дашборд сервера, чтобы выполнить действие.");
        }
        else if (!HasPassword(supplied))
        {
            return Error(403, "Неверный пароль обслуживания.");
        }

        var status = Status(includeBackups: true);
        var backups = status["backups"]?.AsArray() ?? [];
        status.Remove("backups");
        if ((string?)status["state"] == "offline")
            return Results.Json(status, statusCode: 503);

        var capability = action == "list-backups" ? "restore" : action;
        var actions = status["actions"]?.AsArray() ?? new JsonArray("update");
        if (!actions.Any(value => (string?)value == capability))
            return Error(503, "Эта операция недоступна на сервере.");
        if (action == "list-backups")
            return Results.Json(new { backups });

        var queued = action;
        if (action == "restore")
        {
            var archive = body["archive"]?.GetValue<string>();
            if (!QueueProtocol.ValidArchive(archive))
                return Error(400, "Выбери ZIP из списка резервных копий.");
            if (!backups.Any(value => (string?)value == archive))
                return Error(404, "Архив не найден. Обнови список резервных копий.");
            queued = JsonSerializer.Serialize(new { action, archive }) + "\n";
        }

        try
        {
            await using var file = new FileStream(requestFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await file.WriteAsync(Encoding.UTF8.GetBytes(queued));
        }
        catch (IOException) when (File.Exists(requestFile))
        {
            return Results.Json(new { state = "running", message = "На сервере уже выполняется задача." }, statusCode: 409);
        }
        return Results.Json(new { state = "queued", message = "Запрос передан обновлятору." }, statusCode: 202);
    }
    catch (Exception error) when (error is JsonException or InvalidOperationException or NullReferenceException or BadHttpRequestException)
    {
        return Error(400, "Не удалось прочитать запрос.");
    }
});

app.Run();

bool HasPassword(string? supplied) => password is not null && supplied is not null &&
    QueueProtocol.Authenticate(password, supplied);
JsonObject Status(bool includeBackups = false) => QueueProtocol.Status(queue, DateTimeOffset.UtcNow, includeBackups);
static IResult Error(int status, string message) => Results.Json(new { message }, statusCode: status);

internal static partial class QueueProtocol
{
    internal static string LoadPassword(string queue, string? configured)
    {
        if (!string.IsNullOrEmpty(configured))
            return configured;
        Directory.CreateDirectory(queue);
        var path = Path.Combine(queue, "updater-password");
        if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } existing)
            return existing;

        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var staging = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(staging, options))
            using (var writer = new StreamWriter(file))
                writer.WriteLine(password);
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
        return password;
    }

    internal static bool AllowsDashboardOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin;
        var fetchSite = request.Headers["Sec-Fetch-Site"];
        return origin.Count == 1 && string.Equals(origin[0],
            $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase) &&
            (fetchSite.Count == 0 || fetchSite.Count == 1 && fetchSite[0] == "same-origin");
    }

    internal static bool Authenticate(string expected, string supplied) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    internal static JsonObject Status(string queue, DateTimeOffset now, bool includeBackups)
    {
        try
        {
            var status = JsonNode.Parse(File.ReadAllText(Path.Combine(queue, "status.json")))!.AsObject();
            if (!includeBackups)
                status.Remove("backups");
            var requestPath = Path.Combine(queue, "request");
            if (File.Exists(requestPath))
            {
                string request;
                try { request = File.ReadAllText(requestPath); }
                catch (FileNotFoundException) { return status; }
                status["operation"] = request switch
                {
                    "update" => "release.update",
                    "export" => "jellyfin.export",
                    "backup" => "jellyfin.backup",
                    _ when request.StartsWith('{') => "jellyfin.restore",
                    _ => null
                };
                if ((string?)status["state"] != "running")
                {
                    status["state"] = "queued";
                    status["message"] = "Запрос передан обновлятору.";
                }
                return status;
            }
            if (now.ToUnixTimeSeconds() - (status["heartbeat"]?.GetValue<long>() ?? 0) <= 25)
                return status;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or NullReferenceException) { }
        return new JsonObject { ["state"] = "offline", ["message"] = "Обновлятор недоступен. Проверь контейнер release-worker." };
    }

    internal static bool ValidArchive(string? value) => value is not null && ArchiveName().IsMatch(value);

    [GeneratedRegex(@"\Ajellyfin-backup-[0-9]{14}[.]zip\z")]
    private static partial Regex ArchiveName();
}
