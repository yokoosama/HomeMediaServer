using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Launcher;

internal sealed class ReleaseWorker(string root, DockerCli docker, CancellationToken token)
{
    private string Queue => Path.Combine(root, ".media-server-update");
    private string Request => Path.Combine(Queue, "request");

    internal async Task EnableAsync(bool initializePassword)
    {
        var config = await docker.ConfigAsync("updater");
        var password = config["services"]!["updater"]!["environment"]!["UPDATER_PASSWORD"]?.GetValue<string>();
        if (string.IsNullOrEmpty(password) && initializePassword)
        {
            await InstallationFiles.CreateUpdaterPasswordAsync(root);
        }
        await docker.RequireComposeAsync("Could not start the dashboard update API.", initializePassword
            ? ["up", "-d", "--no-deps", "updater"]
            : ["up", "-d", "--force-recreate", "--no-deps", "--pull", "always", "updater"]);
    }

    internal async Task QueueUpdateAsync()
    {
        await using var request = new FileStream(Request, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await request.WriteAsync("update"u8.ToArray(), token);
    }

    internal async Task RunAsync(int? recoveryParent = null)
    {
        using var workerLock = await AcquireWorkerLockAsync();
        if (workerLock is null)
        {
            return;
        }

        using var log = new StreamWriter(Path.Combine(Queue, "archive-updater.log"), append: true) { AutoFlush = true };
        Console.SetOut(log);
        Console.SetError(log);
        if (recoveryParent is { } parent)
        {
            try
            {
                await WriteStateAsync("running", "Восстанавливаются файлы после прерванного обновления.");
                await BackgroundLauncher.WaitForLauncherExitAsync(parent, token);
                using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                new ReleaseTransaction(root).Recover();
                await BackgroundLauncher.ActivateAsync(root, token);
                await InstallationFiles.WriteVersionAsync(root);
                File.Delete(Request);
                await WriteStateAsync("succeeded", "Сервер запущен с предыдущим релизом.");
                BackgroundLauncher.Start(root, handoff: true);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine(error);
                await WriteStateAsync("failed", "Не удалось восстановить файлы. Подробности в archive-updater.log.");
            }
            return;
        }
        var workers = BackgroundLauncher.Workers(root);
        foreach (var directory in Directory.EnumerateDirectories(workers))
        {
            if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-1) &&
                !Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar).Equals(directory, StringComparison.OrdinalIgnoreCase))
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        var state = "idle";
        var message = "Готов к работе.";
        var previousStatus = Path.Combine(Queue, "status.json");
        if (File.Exists(previousStatus))
        {
            try
            {
                var previous = JsonNode.Parse(await File.ReadAllTextAsync(previousStatus, token));
                if (previous?["state"]?.GetValue<string>() is "succeeded" or "failed")
                {
                    state = previous["state"]!.GetValue<string>();
                    message = previous["message"]!.GetValue<string>();
                }
            }
            catch (JsonException) { }
        }
        using var http = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = TimeSpan.FromSeconds(30) };

        while (!token.IsCancellationRequested)
        {
            await WriteStateAsync(state, message);
            if (File.Exists(Request))
            {
                string request;
                try { request = await File.ReadAllTextAsync(Request, token); }
                catch (IOException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    continue;
                }
                if ((request.Length == 0 || request.StartsWith('{') && !request.EndsWith('\n')) &&
                    File.GetLastWriteTimeUtc(Request) > DateTime.UtcNow.AddSeconds(-5))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    continue;
                }

                var restartWorker = false;
                try
                {
                    await WriteStateAsync("running", "Выполняется запрос.");
                    using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (request == "update")
                    {
                        var applied = await ApplyLatestAsync(new ReleaseClient(http), BackgroundLauncher.ActivateAsync);
                        message = applied is null ? "Нового стабильного релиза нет." : $"Развёрнут релиз {applied}.";
                        restartWorker = applied is not null;
                    }
                    else
                    {
                        message = await RunMaintenanceAsync(request);
                    }
                    state = "succeeded";
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    Console.Error.WriteLine(error);
                    state = "failed";
                    message = "Не удалось выполнить запрос. Подробности в .media-server-update/archive-updater.log.";
                }
                finally
                {
                    File.Delete(Request);
                }
                await WriteStateAsync(state, message);
                if (restartWorker)
                {
                    BackgroundLauncher.Start(root, handoff: true);
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    internal async Task<string?> ApplyLatestAsync(ReleaseClient client, Func<string, CancellationToken, Task> activate)
    {
        var transaction = new ReleaseTransaction(root);
        transaction.Recover();
        var installed = ReleaseIdentity.Read(root) ?? throw new InvalidOperationException("Install an archive from GitHub Releases first.");
        var runtime = ReleaseClient.RuntimeId();
        await WriteStateAsync("running", "Проверяется последний стабильный релиз.");
        var asset = await client.FindUpdateAsync(installed, runtime, token);
        if (asset is null)
        {
            return null;
        }

        transaction.Begin();
        try
        {
            await WriteStateAsync("running", $"Скачивается релиз {asset.Tag}.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await client.DownloadAsync(asset, transaction.DownloadPath, timeout.Token);
            var files = ReleaseArchive.Extract(transaction.DownloadPath, transaction.Staging,
                runtime.StartsWith("win-", StringComparison.Ordinal));
            var package = ReleaseIdentity.Read(transaction.Staging);
            if (package is null || package.Tag != asset.Tag || package.Repository != installed.Repository)
            {
                throw new InvalidOperationException("The archive metadata does not match the selected release.");
            }

            await WriteStateAsync("running", $"Развёртывается релиз {asset.Tag}.");
            await transaction.ApplyAsync(files);
            await activate(root, token);
            transaction.Commit();
        }
        catch
        {
            transaction.Recover();
            throw;
        }

        await InstallationFiles.WriteVersionAsync(root);
        return asset.Tag;
    }

    private async Task<string> RunMaintenanceAsync(string request)
    {
        var maintenance = new JellyfinMaintenance(root, docker, token);
        switch (request)
        {
            case "export":
                await maintenance.ExportAsync();
                return "Настройки Jellyfin сохранены.";
            case "backup":
                await maintenance.BackupAsync();
                return "Резервная копия Jellyfin сохранена.";
            default:
                var restore = JsonNode.Parse(request);
                if (restore?["action"]?.GetValue<string>() != "restore")
                {
                    throw new InvalidOperationException("Invalid dashboard request.");
                }
                await maintenance.RestoreAsync(restore["archive"]!.GetValue<string>());
                return "Jellyfin восстановлен и перезапущен.";
        }
    }

    private async Task<FileStream?> AcquireWorkerLockAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                return File.Open(Path.Combine(Queue, "watcher.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), token);
            }
        }
        return null;
    }

    private Task WriteStateAsync(string state, string message)
    {
        var directory = Path.Combine(root, ".jellyfin-backups");
        var backups = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "jellyfin-backup-*.zip")
                .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .Select(Path.GetFileName).OrderDescending(StringComparer.Ordinal).ToArray()
            : [];
        var status = new
        {
            state,
            message,
            actions = new[] { "update", "export", "backup", "restore" },
            backups,
            heartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        return InstallationFiles.WriteAsync(Path.Combine(Queue, "status.json"), JsonSerializer.Serialize(status));
    }
}
