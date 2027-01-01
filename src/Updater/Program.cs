using System.Runtime.InteropServices;
using HomeMediaServer.Updater;

if (args is ["--help"])
{
    Console.WriteLine("Home Media Server release updater");
    return 0;
}

using var shutdown = new CancellationTokenSource();
using var termination = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    shutdown.Cancel();
});
const string root = "/installation";
Directory.CreateDirectory(Path.Combine(root, ".media-server-update"));
var docker = new DockerCli(root, shutdown.Token, logOutput: true);
try
{
    if (args is ["--configure"] or ["--configure-if-needed"])
    {
        await new ComposeDeployment(docker, shutdown.Token).ConfigureAsync(root, args[0] == "--configure-if-needed");
    }
    else
    {
        await new ReleaseWorker(root, docker, shutdown.Token).RunAsync();
    }
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return args.Length == 0 ? 0 : 1;
}
catch (Exception error) when ((args is ["--configure"] or ["--configure-if-needed"]) &&
    error is IOException or InvalidOperationException)
{
    Console.Error.WriteLine($"Automatic setup failed: {error.Message}");
    return 1;
}
return 0;
