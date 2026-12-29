using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeMediaServer.Launcher;

internal sealed partial class JellyfinMaintenance(string root, DockerCli docker, CancellationToken cancellationToken)
{
    private const string ContainerBackupDirectory = "/config/data/data/backups";
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal async Task ExportAsync()
    {
        RequireExistingInstallation();
        var document = await docker.CaptureRequiredComposeAsync("Could not export Jellyfin preferences.",
            "run", "--rm", "--no-deps", "-T", "setup", "python", "/setup.py", "export-jellyfin");
        var snapshot = JsonNode.Parse(document)!.AsObject();
        var output = Path.Combine(root, "config", "jellyfin");
        Directory.CreateDirectory(output);
        foreach (var name in new[] { "branding", "user", "libraries", "server" })
        {
            var json = snapshot[name]?.ToJsonString(IndentedJson) ?? "null";
            await InstallationFiles.WriteAsync(Path.Combine(output, name + ".json"), json + "\n");
        }
        await InstallationFiles.WriteAsync(Path.Combine(output, "custom.css"), snapshot["css"]?.GetValue<string>() ?? "");
        Console.WriteLine($"Exported Jellyfin preferences to {output}");
    }

    internal async Task BackupAsync()
    {
        RequireExistingInstallation();
        var output = Path.Combine(root, ".jellyfin-backups");
        Directory.CreateDirectory(output);
        var result = await docker.CaptureRequiredComposeAsync("Could not create Jellyfin backup.",
            "run", "--rm", "--no-deps", "-T", "setup", "python", "/setup.py", "backup-jellyfin");
        var containerPath = result.Trim();
        if (!ContainerArchivePath().IsMatch(containerPath))
        {
            throw new InvalidOperationException("Jellyfin returned an unexpected backup archive path.");
        }

        var destination = Path.Combine(output, Path.GetFileName(containerPath));
        var staging = TemporaryPath(destination);
        try
        {
            await docker.RequireComposeAsync("Could not copy Jellyfin backup to the host.",
                "cp", "jellyfin:" + containerPath, staging);
            File.Move(staging, destination);
        }
        finally
        {
            File.Delete(staging);
        }
        Console.WriteLine($"Jellyfin backup saved to {destination}");
    }

    internal async Task RestoreAsync(string archive)
    {
        ValidateArchiveName(archive);
        RequireExistingInstallation();
        var source = Path.Combine(root, ".jellyfin-backups", archive);
        var file = new FileInfo(source);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Select a local Jellyfin backup ZIP from .jellyfin-backups.");
        }

        var container = (await docker.CaptureRequiredComposeAsync("Could not locate Jellyfin.",
            "ps", "--status", "running", "-q", "jellyfin")).Trim();
        if (container.Length == 0)
        {
            throw new InvalidOperationException("Jellyfin is not running.");
        }

        var destination = ContainerBackupDirectory + "/" + archive;
        var staging = TemporaryPath(destination);
        await docker.RequireComposeAsync("Could not create the backup directory in Jellyfin.",
            "exec", "-T", "jellyfin", "mkdir", "-p", ContainerBackupDirectory);
        try
        {
            await docker.RequireComposeAsync("Could not copy the archive to Jellyfin.", "cp", source, "jellyfin:" + staging);
            await docker.RequireComposeAsync("Could not place the archive in the Jellyfin backup directory.",
                "exec", "-T", "jellyfin", "mv", "-f", staging, destination);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                await docker.ComposeAsync("exec", "-T", "jellyfin", "rm", "-f", staging);
            }
        }

        var requestedAt = DateTimeOffset.UtcNow.ToString("O");
        await docker.RequireComposeAsync("Jellyfin did not accept the restore request.",
            "run", "--rm", "--no-deps", "-T", "setup", "python", "/setup.py", "restore-jellyfin", archive);
        var deadline = DateTime.UtcNow.AddMinutes(15);
        do
        {
            var logs = await docker.RunAsync(["logs", "--since", requestedAt, container], capture: true);
            if (logs.ExitCode == 0 && RestoreCompleted().IsMatch(logs.Output + "\n" + logs.Error))
            {
                Console.WriteLine("Jellyfin restored and running.");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        } while (DateTime.UtcNow < deadline);
        throw new InvalidOperationException("Jellyfin accepted the archive but did not confirm a successful restore and startup. Check the Jellyfin container logs.");
    }

    internal static void ValidateArchiveName(string archive)
    {
        if (!ArchiveName().IsMatch(archive))
        {
            throw new InvalidOperationException("Invalid Jellyfin backup archive name.");
        }
    }

    private void RequireExistingInstallation()
    {
        if (!File.Exists(Path.Combine(root, ".env")))
        {
            throw new InvalidOperationException("This operation requires an existing .env and a running Jellyfin server.");
        }
    }

    private static string TemporaryPath(string path) => path + "." + Guid.NewGuid().ToString("N") + ".partial";

    [GeneratedRegex(@"\Ajellyfin-backup-[0-9]{14}[.]zip\z")]
    private static partial Regex ArchiveName();

    [GeneratedRegex(@"\A/config/data/(?:data/)?backups/jellyfin-backup-[0-9]{14}[.]zip\z")]
    private static partial Regex ContainerArchivePath();

    [GeneratedRegex("Restored Jellyfin system from .*?Main: Startup complete", RegexOptions.Singleline)]
    private static partial Regex RestoreCompleted();
}
