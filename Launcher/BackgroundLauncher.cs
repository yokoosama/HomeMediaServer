using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HomeMediaServer.Launcher;

internal static class BackgroundLauncher
{
    internal static string Workers(string root) => Path.Combine(root, ".media-server-release", "workers");

    internal static void Start(string root, bool recover = false, bool handoff = false)
    {
        if (!recover && !handoff)
        {
            try
            {
                using var probe = File.Open(Path.Combine(root, ".media-server-update", "watcher.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return; // A watcher already owns the installation.
            }
        }

        var folder = Path.Combine(Workers(root), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var executable = Path.Combine(folder, ReleaseClient.ExecutableName);
        var installedExecutable = Path.Combine(root, ReleaseClient.ExecutableName);
        File.Copy(installedExecutable, executable);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var start = new ProcessStartInfo(executable)
        {
            ArgumentList = { "_watch-release", root },
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (recover)
        {
            start.ArgumentList.Add(Environment.ProcessId.ToString());
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the release updater.");
    }

    internal static void Detach()
    {
        if (!OperatingSystem.IsWindows())
        {
            _ = CreateSession();
        }
    }

    internal static async Task WaitForLauncherExitAsync(int parent, CancellationToken token)
    {
        Process launcher;
        try { launcher = Process.GetProcessById(parent); }
        catch (ArgumentException) { return; }
        using (launcher)
        {
            await launcher.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
        }
    }

    internal static async Task ActivateAsync(string root, CancellationToken token)
    {
        var executable = Path.Combine(root, ReleaseClient.ExecutableName);
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            ArgumentList = { "_activate-release" },
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the new release launcher.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // Keep the lock and staged rollback files until the activation child exits.
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            throw;
        }
        Console.Write(await stdout);
        Console.Error.Write(await stderr);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"The new release failed to start (exit code {process.ExitCode}).");
        }
    }

    [DllImport("libc", EntryPoint = "setsid")]
    private static extern int CreateSession();
}
