using HomeMediaServer.Launcher;

const string usage = """
    Home Media Server

    home-media-server [start [--unattended]]
    home-media-server update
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
    ["backup-jellyfin"] or ["restore-jellyfin", _] or ["update"] or ["_watch-release", _] or
    ["_watch-release", _, _] or ["_activate-release"]))
{
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
var token = cancellation.Token;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    var watcherMode = args is ["_watch-release", ..];
    var activateMode = args is ["_activate-release"];
    var root = watcherMode ? Path.GetFullPath(args[1]) :
        File.Exists(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"))
            ? AppContext.BaseDirectory
            : Environment.CurrentDirectory;
    if (!File.Exists(Path.Combine(root, "docker-compose.yml")))
    {
        throw new InvalidOperationException("Run the launcher from a Home Media Server release directory containing docker-compose.yml.");
    }

    var docker = new DockerCli(root, token, logOutput: watcherMode);
    var worker = new ReleaseWorker(root, docker, token);
    if (watcherMode)
    {
        BackgroundLauncher.Detach();
        await worker.RunAsync(args.Length == 3 ? int.Parse(args[2]) : null);
        return 0;
    }

    if (activateMode)
    {
        // The worker holds the operation lock while this new executable deploys its Compose stack.
        await docker.WaitForLinuxEngineAsync(unattended: false);
        await new StackLauncher(root, docker).StartAsync(activateRelease: true);
        await worker.EnableAsync(initializePassword: false);
        return 0;
    }

    var restore = args is ["restore-jellyfin", var archive] ? archive : null;
    if (restore is not null)
    {
        JellyfinMaintenance.ValidateArchiveName(restore);
    }

    using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var packaged = File.Exists(Path.Combine(root, ReleaseClient.ExecutableName)) &&
        File.Exists(Path.Combine(root, "release-version.json"));
    var transaction = new ReleaseTransaction(root);
    if (packaged && transaction.IsPending)
    {
        BackgroundLauncher.Start(root, recover: true);
        Console.WriteLine("Recovering the interrupted update. See .media-server-update/archive-updater.log.");
        return 0;
    }
    transaction.Recover();
    await docker.WaitForLinuxEngineAsync(args is ["start", "--unattended"]);

    switch (args.FirstOrDefault())
    {
        case "export-jellyfin":
            await new JellyfinMaintenance(root, docker, token).ExportAsync();
            break;
        case "backup-jellyfin":
            await new JellyfinMaintenance(root, docker, token).BackupAsync();
            break;
        case "restore-jellyfin":
            await new JellyfinMaintenance(root, docker, token).RestoreAsync(restore!);
            break;
        case "update":
            if (!packaged || ReleaseIdentity.Read(root) is null || !File.Exists(Path.Combine(root, ".env")))
            {
                throw new InvalidOperationException("Start the installation from a GitHub Release archive before requesting updates.");
            }
            await worker.EnableAsync(initializePassword: true);
            operationLock.Dispose();
            await worker.QueueUpdateAsync();
            BackgroundLauncher.Start(root);
            Console.WriteLine("Update queued. See the dashboard or .media-server-update/archive-updater.log.");
            break;
        default:
            await new StackLauncher(root, docker).StartAsync();
            if (packaged)
            {
                try
                {
                    _ = ReleaseIdentity.Read(root);
                    await worker.EnableAsync(initializePassword: true);
                    BackgroundLauncher.Start(root);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Warning: the dashboard updater could not start. {error.Message}");
                }
            }
            break;
    }

    return 0;
}
catch (OperationCanceledException) when (token.IsCancellationRequested)
{
    return 130;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
    or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
