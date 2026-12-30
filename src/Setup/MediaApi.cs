using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Setup;

internal delegate JsonNode? Request(string route, JsonNode? payload = null, string? method = null, int timeout = 30);

internal sealed class MediaApi(HttpClient http)
{
    internal JsonNode? Json(string url, JsonNode? payload = null, string? method = null, int timeout = 30,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var content = payload is null ? null : new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        var response = Send(url, content, method, timeout, headers);
        return response.Length == 0 ? null : JsonNode.Parse(response);
    }

    internal string Send(string url, HttpContent? content = null, string? method = null, int timeout = 30,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method ?? (content is null ? "GET" : "POST")), url);
        request.Content = content;
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        try
        {
            using var response = http.SendAsync(request, limit.Token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} from {new Uri(url).GetLeftPart(UriPartial.Path)}",
                    null, response.StatusCode);
            return response.Content.ReadAsStringAsync(limit.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new TimeoutException($"{request.Method} {new Uri(url).GetLeftPart(UriPartial.Path)} timed out after {timeout} seconds.");
        }
    }

    internal static T WaitFor<T>(Func<T> check, string service)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Exception? last = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(120))
        {
            try { return check(); }
            catch (Exception error) when (error is IOException or HttpRequestException or
                TimeoutException or System.Xml.XmlException or JsonException)
            {
                last = error;
                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
        }
        throw new InvalidOperationException($"{service} did not become ready within 120 seconds. Last error: {last?.Message}");
    }

    internal static HttpClient NewClient(HttpMessageHandler? handler = null)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }
}

internal static class Json
{
    internal static JsonObject Object(object value) => JsonSerializer.SerializeToNode(value)!.AsObject();
    internal static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    internal static IEnumerable<JsonObject> Items(this JsonNode? node) =>
        node is null ? [] : node.AsArray().Select(item => item!.AsObject());
    internal static string Text(this JsonNode? node, string key) => node?[key]?.ToString() ?? "";
    internal static bool Flag(this JsonNode? node, string key) => node?[key]?.GetValue<bool>() ?? false;
    internal static JsonObject Map(this JsonNode? node, string key) => node?[key]?.AsObject() ?? [];
    internal static JsonObject Select(this JsonObject value, Func<string, bool> include) =>
        new(value.Where(entry => include(entry.Key)).Select(entry => KeyValuePair.Create(entry.Key, entry.Value?.DeepClone())));
    internal static bool Merge(this JsonObject target, JsonObject patch)
    {
        var changed = false;
        foreach (var (name, value) in patch)
            if (!JsonNode.DeepEquals(target[name], value))
            {
                target[name] = value?.DeepClone();
                changed = true;
            }
        return changed;
    }
    internal static string Query(params (string Name, string Value)[] values) =>
        string.Join('&', values.Select(pair => $"{Uri.EscapeDataString(pair.Name)}={Uri.EscapeDataString(pair.Value)}"));
}
