using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Launcher;

internal sealed partial record ReleaseIdentity(
    [property: JsonPropertyName("repository")] string Repository,
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("commit")] string Commit)
{
    internal static ReleaseIdentity? Read(string root)
    {
        var path = Path.Combine(root, "release-version.json");
        if (!File.Exists(path))
        {
            return null;
        }
        var release = JsonSerializer.Deserialize<ReleaseIdentity>(File.ReadAllText(path));
        if (release is null || !RepositoryPattern().IsMatch(release.Repository ?? "") ||
            !CommitPattern().IsMatch(release.Commit ?? ""))
        {
            throw new InvalidOperationException("The installation has invalid release metadata.");
        }
        _ = ParseTag(release.Tag);
        return release;
    }

    internal static Version ParseTag(string? tag) =>
        tag is not null && TagPattern().IsMatch(tag) && Version.TryParse(tag[1..], out var version)
            ? version
            : throw new InvalidOperationException("Expected a stable GitHub release version (vX.Y.Z).");

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+\z")]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"\A[0-9a-f]{40}(?:[0-9a-f]{24})?\z")]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"\Av(0|[1-9][0-9]*)[.](0|[1-9][0-9]*)[.](0|[1-9][0-9]*)\z")]
    private static partial Regex TagPattern();
}

internal sealed record ReleaseAsset(string Tag, string Url, string Digest, long Size);

internal sealed class ReleaseClient(HttpClient http)
{
    internal const long MaxArchive = 250 * 1024 * 1024;
    internal static string ExecutableName => OperatingSystem.IsWindows() ? "home-media-server.exe" : "home-media-server";

    internal static string RuntimeId()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" :
            OperatingSystem.IsMacOS() ? "osx" : throw new InvalidOperationException("This OS has no release archive.");
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => throw new InvalidOperationException("This CPU architecture has no release archive.")
        };
        return os + "-" + arch;
    }

    internal async Task<ReleaseAsset?> FindUpdateAsync(ReleaseIdentity installed, string runtime, CancellationToken token)
    {
        var url = $"https://api.github.com/repos/{installed.Repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("HomeMediaServer");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token);
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
        {
            throw new InvalidOperationException("GitHub did not return a stable release.");
        }

        var tag = release.GetProperty("tag_name").GetString();
        if (ReleaseIdentity.ParseTag(tag) <= ReleaseIdentity.ParseTag(installed.Tag))
        {
            return null;
        }
        var extension = runtime.StartsWith("win-", StringComparison.Ordinal) ? "zip" : "tar.gz";
        var name = $"HomeMediaServer-{tag}-{runtime}.{extension}";
        var download = $"https://github.com/{installed.Repository}/releases/download/{tag}/{name}";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
            {
                continue;
            }

            var digest = asset.GetProperty("digest").GetString();
            var size = asset.GetProperty("size").GetInt64();
            if (asset.GetProperty("state").GetString() != "uploaded" ||
                asset.GetProperty("browser_download_url").GetString() != download ||
                digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit) || size is <= 0 or > MaxArchive)
            {
                throw new InvalidOperationException("GitHub returned invalid archive metadata.");
            }
            return new ReleaseAsset(tag!, download, digest[7..], size);
        }
        throw new InvalidOperationException($"Release {tag} has no archive for {runtime}.");
    }

    internal async Task DownloadAsync(ReleaseAsset asset, string destination, CancellationToken token)
    {
        using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(destination);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            received += read;
            if (received > asset.Size)
            {
                throw new InvalidOperationException("The downloaded archive is larger than advertised.");
            }
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }

        if (received != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The downloaded archive does not match the GitHub release digest.");
        }
    }
}
