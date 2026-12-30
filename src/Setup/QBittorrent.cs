using System.Net;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Setup;

internal static class QBittorrent
{
    internal static void Configure(string user, string password, string initialPassword)
    {
        const string address = "http://qbittorrent:5080";
        var cookies = new CookieContainer();
        using var http = MediaApi.NewClient(new HttpClientHandler { CookieContainer = cookies });
        var api = new MediaApi(http);
        var headers = new Dictionary<string, string> { ["Referer"] = address + "/" };

        string Send(string route, Dictionary<string, string>? form = null)
        {
            using var content = form is null ? null : new FormUrlEncodedContent(form);
            return api.Send($"{address}/api/v2/{route}", content, timeout: 15, headers: headers);
        }

        Configure(user, password, initialPassword, Send, () =>
        {
            foreach (Cookie cookie in cookies.GetAllCookies())
                cookie.Expired = true;
        });
    }

    internal static void Configure(string user, string password, string initialPassword,
        Func<string, Dictionary<string, string>?, string> send, Action resetSession)
    {
        if (password.Length < 6)
            throw new InvalidOperationException("Set QBITTORRENT_PASSWORD to a strong password of at least 6 characters.");
        bool Login(string value)
        {
            resetSession();
            try
            {
                var response = send("auth/login", new() { ["username"] = user, ["password"] = value }).Trim();
                return response is "" or "Ok.";
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { return false; }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
            { throw new InvalidOperationException("qBittorrent blocked the login request. Check its logs for an IP ban or WebUI host restriction."); }
        }

        var authorized = MediaApi.WaitFor(() => Login(password), "qBittorrent");
        if (!authorized && (initialPassword.Length == 0 || initialPassword == password || !Login(initialPassword)))
            throw new InvalidOperationException("qBittorrent rejected the password. Check the current or temporary password in the container logs.");
        var preferences = JsonNode.Parse(send("app/preferences", null))!;
        var changes = new JsonObject();
        if (preferences.Text("save_path").TrimEnd('/') != "/data/torrents")
        {
            if (preferences.Flag("save_path_changed_tmm_enabled") &&
                JsonNode.Parse(send("torrents/info", null))?.AsArray().Count > 0)
                throw new InvalidOperationException("Changing the qBittorrent save path would relocate existing jobs. Migrate them first.");
            changes["save_path"] = "/data/torrents";
        }
        if (preferences.Flag("temp_path_enabled") && preferences.Text("temp_path").TrimEnd('/') != "/data/torrents")
            changes["temp_path"] = "/data/torrents";
        if (!authorized)
            changes["web_ui_password"] = password;
        if (changes.Count != 0)
        {
            send("app/setPreferences", new() { ["json"] = changes.ToJsonString() });
            if (!Login(password))
                throw new InvalidOperationException("qBittorrent did not accept the permanent password.");
        }
    }
}
