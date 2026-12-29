using HomeMediaServer.Launcher;

const string usage = """
    Home Media Server

    home-media-server [start [--unattended]]
    home-media-server export-jellyfin
    home-media-server backup-jellyfin
    home-media-server restore-jellyfin jellyfin-backup-YYYYMMDDhhmmss.zip

    The launcher uses docker-compose.yml next to the executable or in the current directory.
    """;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

if (args is not ([] or ["start"] or ["start", "--unattended"] or ["export-jellyfin"] or
    ["backup-jellyfin"] or ["restore-jellyfin", _]))
{
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    var root = File.Exists(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"))
        ? AppContext.BaseDirectory
        : Environment.CurrentDirectory;
    if (!File.Exists(Path.Combine(root, "docker-compose.yml")))
    {
        throw new InvalidOperationException("Run the launcher from a Home Media Server release directory containing docker-compose.yml.");
    }

    var restore = args is ["restore-jellyfin", var archive] ? archive : null;
    if (restore is not null)
    {
        JellyfinMaintenance.ValidateArchiveName(restore);
    }

    using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var docker = new DockerCli(root, cancellation.Token);
    await docker.WaitForLinuxEngineAsync(args is ["start", "--unattended"]);

    switch (args.FirstOrDefault())
    {
        case "export-jellyfin":
            await new JellyfinMaintenance(root, docker, cancellation.Token).ExportAsync();
            break;
        case "backup-jellyfin":
            await new JellyfinMaintenance(root, docker, cancellation.Token).BackupAsync();
            break;
        case "restore-jellyfin":
            await new JellyfinMaintenance(root, docker, cancellation.Token).RestoreAsync(restore!);
            break;
        default:
            await new StackLauncher(root, docker).StartAsync();
            break;
    }

    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    return 130;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
    or System.Text.Json.JsonException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
