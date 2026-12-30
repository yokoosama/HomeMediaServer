using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Updater;

internal static class InstallationFiles
{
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
            universal = true,
            modified = false,
            upstream = new { repository = package?["repository"]?.GetValue<string>() ?? "yokoosama/HomeMediaServer" }
        };
        await WriteAsync(Path.Combine(publicDirectory, "version.json"), JsonSerializer.Serialize(version));
    }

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

}
