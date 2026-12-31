using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

internal sealed class JellyfinDashboard(HttpClient http, string username, string password)
{
    internal const string AppName = "HomeMediaServer Dashboard";
    private const string BaseUrl = "http://jellyfin:8096/";
    private const string Authorization =
        """MediaBrowser Client="HomeMediaServer Dashboard", Device="Docker", DeviceId="media-stack-dashboard", Version="1.0" """;

    private string? apiKey;
    private DateTimeOffset retryLoginAt;

    internal bool Configured => !string.IsNullOrEmpty(password);

    internal async Task<HashSet<string>> ReadPaths(CancellationToken token)
    {
        apiKey ??= await FindOrCreateKey(token);
        using var request = AuthenticatedRequest(HttpMethod.Get,
            "Items?Recursive=true&IncludeItemTypes=Movie,Episode&Fields=Path&SortBy=DateCreated" +
            "&SortOrder=Descending&Limit=200&EnableTotalRecordCount=false", apiKey);
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            apiKey = null;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return result.GetProperty("Items").EnumerateArray()
            .Select(item => item.TryGetProperty("Path", out var path) ? path.GetString() : null)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    private async Task<string> FindOrCreateKey(CancellationToken token)
    {
        if (DateTimeOffset.UtcNow < retryLoginAt)
            throw new HttpRequestException("Jellyfin login is cooling down.");

        var status = await http.GetFromJsonAsync<JsonElement>(BaseUrl + "System/Info/Public", token);
        if (!status.GetProperty("StartupWizardCompleted").GetBoolean())
            throw new HttpRequestException("Jellyfin setup is in progress.");

        using var login = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "Users/AuthenticateByName");
        login.Headers.Add("Authorization", Authorization.TrimEnd());
        login.Content = JsonContent.Create(new { Username = username, Pw = password });
        using var response = await http.SendAsync(login, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            retryLoginAt = DateTimeOffset.UtcNow.AddMinutes(5);
        response.EnsureSuccessStatusCode();
        var credentials = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        var session = credentials.GetProperty("AccessToken").GetString();
        if (string.IsNullOrWhiteSpace(session))
            throw new JsonException("Jellyfin did not issue a session token.");

        try
        {
            var key = await FindKey(session, token);
            if (key is not null)
                return key;

            using var create = AuthenticatedRequest(HttpMethod.Post, "Auth/Keys?app=" + Uri.EscapeDataString(AppName), session);
            using var created = await http.SendAsync(create, token);
            created.EnsureSuccessStatusCode();
            return await FindKey(session, token) ?? throw new JsonException("Jellyfin did not list the dashboard key.");
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            retryLoginAt = DateTimeOffset.UtcNow.AddMinutes(5);
            throw;
        }
        finally
        {
            using var logout = AuthenticatedRequest(HttpMethod.Post, "Sessions/Logout", session);
            try
            {
                using var result = await http.SendAsync(logout, token);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                // A failed logout must not discard a successfully provisioned API key.
            }
        }
    }

    private async Task<string?> FindKey(string session, CancellationToken token)
    {
        using var request = AuthenticatedRequest(HttpMethod.Get, "Auth/Keys", session);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var keys = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        foreach (var item in keys.GetProperty("Items").EnumerateArray())
        {
            // Jellyfin 12.4 reports IsActive=false even for usable API keys.
            if (item.GetProperty("AppName").GetString() == AppName &&
                item.GetProperty("AccessToken").GetString() is { Length: > 0 } key)
                return key;
        }
        return null;
    }

    private static HttpRequestMessage AuthenticatedRequest(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("Authorization", Authorization.TrimEnd() + $", Token=\"{token}\"");
        return request;
    }
}
