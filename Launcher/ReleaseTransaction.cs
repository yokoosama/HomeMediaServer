using System.Text.Json;

namespace HomeMediaServer.Launcher;

internal sealed class ReleaseTransaction(string root)
{
    internal const string Inventory = "release-files.json";
    private string Work => Path.Combine(root, ".media-server-release", "transaction");
    internal string Staging => Path.Combine(Work, "files");
    internal string DownloadPath => Path.Combine(Work, "download");
    private string Journal => Path.Combine(Work, "journal.json");
    internal bool IsPending => File.Exists(Journal);

    internal void Recover()
    {
        RejectLink(Path.GetDirectoryName(Work)!);
        RejectLink(Work);
        if (!Directory.Exists(Work))
        {
            return;
        }

        if (File.Exists(Journal))
        {
            var changes = JsonSerializer.Deserialize<Change[]>(File.ReadAllText(Journal)) ??
                throw new InvalidOperationException("The update journal is unreadable.");
            foreach (var change in changes)
            {
                var destination = Destination(change.Path);
                if (change.Existed)
                {
                    ReplaceFile(Path.Combine(Work, "backup", change.Path), destination);
                }
                else
                {
                    DeleteFile(destination);
                }
            }
        }
        Directory.Delete(Work, recursive: true);
    }

    internal void Begin()
    {
        Recover();
        Directory.CreateDirectory(Staging);
    }

    internal async Task ApplyAsync(IReadOnlyCollection<string> incoming)
    {
        var previousPath = Destination(Inventory);
        var previous = File.Exists(previousPath)
            ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(previousPath)) ?? []
            : [];
        var files = incoming.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();
        foreach (var path in files.Concat(previous).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var destination = Destination(path);
            var exists = File.Exists(destination);
            if (ReleaseArchive.IsUserConfiguration(path) && (exists || !files.Contains(path)))
            {
                continue;
            }

            changes.Add(new Change(path, exists));
            if (exists)
            {
                var backup = Path.Combine(Work, "backup", path);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(destination, backup);
            }
        }

        // Record everything before changing the first live file so startup can recover interrupted updates.
        await InstallationFiles.WriteAsync(Journal, JsonSerializer.Serialize(changes), privateFile: true);
        foreach (var change in changes)
        {
            var destination = Destination(change.Path);
            if (files.Contains(change.Path))
            {
                ReplaceFile(Path.Combine(Staging, change.Path), destination);
            }
            else
            {
                DeleteFile(destination);
            }
        }
    }

    internal void Commit()
    {
        File.Delete(Journal);
        try { Directory.Delete(Work, recursive: true); }
        catch (IOException) { } // The next update can remove committed staging files.
        catch (UnauthorizedAccessException) { }
    }

    private string Destination(string path)
    {
        if (!ReleaseArchive.IsManagedPath(path))
        {
            throw new InvalidOperationException("The update inventory contains an unexpected path.");
        }
        var destination = root;
        foreach (var part in path.Split('/'))
        {
            destination = Path.Combine(destination, part);
            RejectLink(destination);
        }
        return destination;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Cannot replace a linked installation path: {path}.");
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void ReplaceFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            File.Copy(source, temporary);
            if (!OperatingSystem.IsWindows() && Path.GetFileName(destination) == ReleaseClient.ExecutableName)
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record Change(string Path, bool Existed);
}
