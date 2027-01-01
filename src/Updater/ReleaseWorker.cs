using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Updater;

internal sealed class ReleaseWorker(string root, DockerCli docker, CancellationToken token)
{
    private string Queue => Path.Combine(root, ".media-server-update");
    private string Request => Path.Combine(Queue, "request");
    private string? currentOperation;

    internal async Task RunAsync()
    {
        using var workerLock = await AcquireWorkerLockAsync();
        if (workerLock is null)
        {
            return;
        }

        new ReleaseTransaction(root).Recover();
        if (!File.Exists(Path.Combine(Queue, "public", "version.json")) && ReleaseIdentity.Read(root) is not null)
        {
            await InstallationFiles.WriteVersionAsync(root);
        }
        var deployment = new ComposeDeployment(docker, token);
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
                    currentOperation = previous["operation"]?.GetValue<string>();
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

                var operation = request switch
                {
                    "update" => "release.update",
                    "export" => "jellyfin.export",
                    "backup" => "jellyfin.backup",
                    _ when request.StartsWith('{') => "jellyfin.restore",
                    _ => "request.process"
                };
                currentOperation = operation;
                var operationId = Guid.NewGuid().ToString("N");
                var started = Stopwatch.GetTimestamp();
                Log(operation, "started", "info", "Выполняется запрос.", operationId);
                try
                {
                    await WriteStateAsync("running", "Выполняется запрос.");
                    using var operationLock = File.Open(Path.Combine(root, ".media-server-start.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (request == "update")
                    {
                        var applied = await ApplyLatestAsync(new ReleaseClient(http),
                            (installation, cancellation) => deployment.ActivateAsync(installation, cancellation,
                                progress => WriteStateAsync("running", progress)), operationId,
                            staging => deployment.PrepareImagesAsync(root, staging, progress => WriteStateAsync("running", progress)));
                        message = applied is null ? "Нового стабильного релиза нет." : $"Развёрнут релиз {applied}.";
                    }
                    else
                    {
                        message = await RunMaintenanceAsync(request, deployment);
                    }
                    state = "succeeded";
                    Log(operation, state, "info", message, operationId, durationMs: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    state = "failed";
                    message = "Не удалось выполнить запрос. Подробности в логах контейнера release-worker.";
                    Log(operation, state, "error", message, operationId,
                        durationMs: Stopwatch.GetElapsedTime(started).TotalMilliseconds, error: error);
                }
                finally
                {
                    File.Delete(Request);
                }
                await WriteStateAsync(state, message);

            }

            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    internal async Task<string?> ApplyLatestAsync(ReleaseClient client, Func<string, CancellationToken, Task> activate,
        string? operationId = null, Func<string, Task>? prepare = null)
    {
        var transaction = new ReleaseTransaction(root);
        transaction.Recover();
        var installed = ReleaseIdentity.Read(root) ?? throw new InvalidOperationException("Install an archive from GitHub Releases first.");
        await WriteStateAsync("running", "Проверяется последний стабильный релиз.");
        var asset = await client.FindUpdateAsync(installed, token);
        if (asset is null)
        {
            return null;
        }

        transaction.Begin();
        try
        {
            var downloadMessage = $"Скачивается релиз {asset.Tag}.";
            Log("release.download", "started", "info", downloadMessage, operationId, asset.Tag);
            await WriteStateAsync("running", downloadMessage);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await client.DownloadAsync(asset, transaction.DownloadPath, timeout.Token);
            var files = ReleaseArchive.Extract(transaction.DownloadPath, transaction.Staging);
            var package = ReleaseIdentity.Read(transaction.Staging);
            if (package is null || package.Tag != asset.Tag || package.Repository != installed.Repository)
            {
                throw new InvalidOperationException("The archive metadata does not match the selected release.");
            }

            if (prepare is not null)
            {
                await prepare(transaction.Staging);
            }

            var deployMessage = $"Развёртывается релиз {asset.Tag}.";
            Log("release.deploy", "started", "info", deployMessage, operationId, asset.Tag);
            await WriteStateAsync("running", deployMessage);
            await transaction.ApplyAsync(files);
            await activate(root, token);
            transaction.Commit();
        }
        catch
        {
            var needsRollback = transaction.IsPending;
            transaction.Recover();
            if (needsRollback)
            {
                Log("release.rollback", "succeeded", "warning", "Файлы установки восстановлены.", operationId, asset.Tag);
            }
            throw;
        }

        await InstallationFiles.WriteVersionAsync(root);
        return asset.Tag;
    }

    private async Task<string> RunMaintenanceAsync(string request, ComposeDeployment deployment)
    {
        using var model = await deployment.RenderAsync();
        var maintenance = new JellyfinMaintenance(root, model.Docker, token);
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

    private static void Log(string operation, string status, string level, string message, string? operationId,
        string? release = null, double? durationMs = null, Exception? error = null)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow,
            operation,
            status,
            loglevel = level,
            message,
            operation_id = operationId,
            release,
            duration_ms = durationMs,
            exception = error?.ToString()
        }));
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
            operation = currentOperation,
            actions = new[] { "update", "export", "backup", "restore" },
            backups,
            heartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        return InstallationFiles.WriteAsync(Path.Combine(Queue, "status.json"), JsonSerializer.Serialize(status));
    }
}
