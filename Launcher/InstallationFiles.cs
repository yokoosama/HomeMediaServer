using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Launcher;

internal static partial class InstallationFiles
{
    internal const string EnableLanAfterSetup = "# Enable Jellyfin on the LAN after successful setup.";

    internal static async Task CreateEnvAsync(string root)
    {
        var path = Path.Combine(root, ".env");
        if (File.Exists(path))
        {
            return;
        }

        var media = OperatingSystem.IsWindows() && Directory.Exists("D:/") ? "D:/dem0n/media" : "./media";
        var template = await File.ReadAllTextAsync(Path.Combine(root, ".env.example"));
        var content = template.Replace("MEDIA_ROOT=D:/dem0n/media", $"MEDIA_ROOT='{media}'")
            .Replace("QBITTORRENT_PASSWORD=", $"QBITTORRENT_PASSWORD={Password()}")
            .Replace("JELLYFIN_ADMIN_PASSWORD=", $"JELLYFIN_ADMIN_PASSWORD={Password()}");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            content = content.Replace("PUID=1000", $"PUID={GetUserId()}")
                .Replace("PGID=1000", $"PGID={GetGroupId()}");
        }
        await WriteAsync(path, $"{content.TrimEnd()}\n\n{EnableLanAfterSetup}\n", privateFile: true);
        Console.WriteLine($"Created .env with generated passwords. Media folder: {media}");
    }

    internal static async Task CreateUpdaterPasswordAsync(string root)
    {
        var path = Path.Combine(root, ".env");
        var content = await File.ReadAllTextAsync(path);
        var line = "UPDATER_PASSWORD=" + Password();
        var updated = UpdaterPasswordLine().IsMatch(content)
            ? UpdaterPasswordLine().Replace(content, line)
            : content.TrimEnd() + "\n\n" + line + "\n";
        await WriteAsync(path, updated, privateFile: true);
    }

    internal static async Task WriteVersionAsync(string root)
    {
        var packagePath = Path.Combine(root, "release-version.json");
        var package = File.Exists(packagePath) ? JsonNode.Parse(await File.ReadAllTextAsync(packagePath)) : null;
        var publicDirectory = Path.Combine(root, ".media-server-update", "public");
        Directory.CreateDirectory(publicDirectory);
        var version = new
        {
            commit = package?["commit"]?.GetValue<string>(),
            tag = package?["tag"]?.GetValue<string>(),
            runtime = File.Exists(Path.Combine(root, ReleaseClient.ExecutableName)) ? ReleaseClient.RuntimeId() : null,
            modified = false,
            upstream = new { repository = package?["repository"]?.GetValue<string>() ?? "yokoosama/HomeMediaServer" }
        };
        await WriteAsync(Path.Combine(publicDirectory, "version.json"), JsonSerializer.Serialize(version));
    }

    internal static bool HasExplicitJellyfinBind(string env) =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JELLYFIN_BIND_IP")) || JellyfinBindLine().IsMatch(env);

    internal static async Task WriteAsync(string path, string content, bool privateFile = false)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (privateFile && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            await using (var stream = new FileStream(temporary, options))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(content);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string Password() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(18));

    [GeneratedRegex(@"(?m)^\s*(?:export[ \t]+)?JELLYFIN_BIND_IP[ \t]*=")]
    private static partial Regex JellyfinBindLine();

    [GeneratedRegex(@"(?m)^[ \t]*(?:export[ \t]+)?UPDATER_PASSWORD[ \t]*=[^\r\n]*")]
    private static partial Regex UpdaterPasswordLine();

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUserId();

    [DllImport("libc", EntryPoint = "getgid")]
    private static extern uint GetGroupId();
}
