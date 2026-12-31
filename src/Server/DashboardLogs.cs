using System.Globalization;
using System.Net;
using System.Text.Json;

internal sealed class DashboardLogs(HttpClient loki)
{
    internal const int Limit = 200;

    internal async Task<LogResults> ReadAsync(LogRequest request, CancellationToken token)
    {
        var end = DateTimeOffset.UtcNow;
        var query = ServiceLogQuery.DashboardQuery(request.Service, request.Operation ?? "", request.Status ?? "",
            request.Level ?? "", request.Search ?? "");
        var rowsTask = ReadRowsAsync(query, end, request.Minutes, token);
        var optionsTask = request.IncludeOptions
            ? ReadOptionsAsync(end, request.Minutes, token)
            : Task.FromResult<LogOption[]?>(null);
        await Task.WhenAll(rowsTask, optionsTask);
        return new LogResults(await rowsTask, await optionsTask, Limit);
    }

    private async Task<LogEntry[]> ReadRowsAsync(string query, DateTimeOffset end, int minutes, CancellationToken token)
    {
        var url = "/loki/api/v1/query_range?query=" + Uri.EscapeDataString(query) +
            $"&start={Nanoseconds(end.AddMinutes(-minutes))}&end={Nanoseconds(end)}&direction=backward&limit={Limit}";
        using var data = await GetAsync(url, token);
        var entries = new List<(long Timestamp, LogEntry Entry)>();
        foreach (var stream in Results(data))
        {
            var fields = stream.GetProperty("stream");
            foreach (var value in stream.GetProperty("values").EnumerateArray())
            {
                var timestamp = long.Parse(value[0].GetString()!, CultureInfo.InvariantCulture);
                var time = DateTimeOffset.FromUnixTimeMilliseconds(timestamp / 1_000_000);
                var raw = value[1].GetString() ?? "";
                entries.Add((timestamp, new LogEntry(time, Field(fields, "service_name"), Field(fields, "operation"),
                    Field(fields, "status"), Field(fields, "level"), Field(fields, "display_message") ?? raw, raw)));
            }
        }
        return entries.OrderByDescending(row => row.Timestamp).Select(row => row.Entry).Take(Limit).ToArray();
    }

    private async Task<LogOption[]?> ReadOptionsAsync(DateTimeOffset end, int minutes, CancellationToken token)
    {
        var query = Uri.EscapeDataString(ServiceLogQuery.DropdownQuery(minutes));
        using var data = await GetAsync($"/loki/api/v1/query?query={query}&time={Nanoseconds(end)}", token);
        return Results(data).Select(row => row.GetProperty("metric"))
            .Select(fields => new LogOption(Field(fields, "service_name"), Field(fields, "operation"), Field(fields, "status")))
            .ToArray();
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken token)
    {
        using var response = await loki.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("Loki could not return dashboard logs.", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }

    private static JsonElement.ArrayEnumerator Results(JsonDocument data) =>
        data.RootElement.GetProperty("data").GetProperty("result").EnumerateArray();

    private static string? Field(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text ? text : null;

    private static long Nanoseconds(DateTimeOffset time) => time.ToUnixTimeMilliseconds() * 1_000_000;
}

internal sealed record LogRequest(string? Password, int Minutes, string? Service, string? Operation, string? Status,
    string? Level, string? Search, bool IncludeOptions)
{
    internal bool IsValid() =>
        Minutes is 15 or 60 or 360 or 1440 &&
        (Service is null || (Service.Length is > 0 and <= 100 && Service.All(
            character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))) &&
        Operation?.Length is null or <= 200 && Status?.Length is null or <= 100 &&
        Level is null or "" or "trace" or "debug" or "info" or "warning" or "error" or "critical" &&
        Search?.Length is null or <= 500;
}

internal sealed record LogEntry(DateTimeOffset Timestamp, string? Service, string? Operation, string? Status,
    string? Level, string Message, string Original);
internal sealed record LogOption(string? Service, string? Operation, string? Status);
internal sealed record LogResults(LogEntry[] Rows, LogOption[]? Options, int Limit);
