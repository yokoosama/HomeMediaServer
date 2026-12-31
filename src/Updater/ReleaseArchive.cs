using System.IO.Compression;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Updater;

internal static partial class ReleaseArchive
{
    private const long MaxExpandedSize = 512 * 1024 * 1024;
    private const int MaxEntries = 3000;

    internal static IReadOnlyCollection<string> Extract(string archive, string staging)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = 0;
        long remaining = MaxExpandedSize;
        using var source = File.OpenRead(archive);

        using var reader = new ZipArchive(source);
        foreach (var entry in reader.Entries)
        {
            var type = (entry.ExternalAttributes >> 16) & 0xF000;
            var directory = entry.FullName.EndsWith('/');
            if (type is not (0 or 0x4000 or 0x8000) || (type == 0x4000 && !directory) ||
                (type == 0x8000 && directory) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Release ZIP contains a link or unsupported entry.");
            }
            using var contents = entry.Open();
            ExtractEntry(entry.FullName, contents, entry.Length, directory);
        }

        string[] required = ["docker-compose.yml", ".env.example", "release-version.json"];
        var hasDashboard = new[] { "src/Dashboard", "dashboard" }.Any(directory =>
            files.Contains(directory + "/index.html.template") && files.Contains(directory + "/default.conf"));
        string[] buildFiles = ["src/Updater/Dockerfile", "src/Setup/Dockerfile", "src/Server/Dockerfile"];
        var hasRuntimeFiles = files.Contains("src/Monitoring/compose.yml") && files.Contains("src/Updater/refresh-worker.sh") &&
            files.Contains("src/Dashboard/index.html.template") && files.Contains("src/Dashboard/default.conf");
        var hasInstallFiles = buildFiles.Any(files.Contains) ? buildFiles.All(files.Contains) : hasRuntimeFiles;
        if (!hasDashboard || !hasInstallFiles || required.Any(path => !files.Contains(path)))
        {
            throw new InvalidOperationException("The release archive is missing required installation files.");
        }
        return files;

        void ExtractEntry(string name, Stream content, long length, bool directory)
        {
            if (++entries > MaxEntries || length < 0 || (remaining -= length) < 0)
            {
                throw new InvalidOperationException("The release archive exceeds extraction limits.");
            }
            var path = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
            if (path is ".media-server-update/" or ".media-server-update/public/" or ".media-server-update/public/version.json")
            {
                return;
            }
            if (directory)
            {
                path = path.TrimEnd('/');
                if (path.Length == 0 && name is "." or "./")
                {
                    return;
                }
                if (path is not ("src" or "config" or "media" or "media/movies" or "media/anime" or "media/tvshows" or "media/torrents") && !IsManagedPath(path + "/entry"))
                {
                    throw new InvalidOperationException("Release archive contains an unexpected directory.");
                }
                return;
            }

            if (!IsManagedPath(path) || !files.Add(path))
            {
                throw new InvalidOperationException("Release archive contains an unexpected or duplicate path.");
            }

            var destination = Path.Combine(staging, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var output = new FileStream(destination, FileMode.CreateNew);
            var buffer = new byte[64 * 1024];
            long copied = 0;
            int read;
            while ((read = content.Read(buffer)) != 0)
            {
                copied += read;
                if (copied > length)
                {
                    throw new InvalidOperationException("An archive entry is larger than advertised.");
                }
                output.Write(buffer, 0, read);
            }
            if (copied != length)
            {
                throw new InvalidOperationException("An archive entry is incomplete.");
            }
        }
    }

    internal static bool IsManagedPath(string path)
    {
        if (path.Split('/').Any(part => part is "." or ".." || !SafeComponent().IsMatch(part) ||
            part.EndsWith('.') || WindowsDevice().IsMatch(part)))
        {
            return false;
        }
        return path is ".env.example" or ".gitignore" or "LICENSE" or "README.md" or "docker-compose.yml" or
            "release-version.json" or ReleaseTransaction.Inventory or "compose.updater.yml" ||
            path.StartsWith("src/", StringComparison.Ordinal) ||
            path.StartsWith("Worker/", StringComparison.Ordinal) ||
            path.StartsWith("dashboard/", StringComparison.Ordinal) ||
            path.StartsWith("scripts/", StringComparison.Ordinal) ||
            path.StartsWith("updater/", StringComparison.Ordinal) ||
            path.StartsWith("config/jellyfin/", StringComparison.Ordinal);
    }

    internal static bool IsUserConfiguration(string path) => path.StartsWith("config/jellyfin/", StringComparison.OrdinalIgnoreCase) &&
        !path.Equals("config/jellyfin/enhanced.json", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+\z")]
    private static partial Regex SafeComponent();

    [GeneratedRegex(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:[.]|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsDevice();
}
