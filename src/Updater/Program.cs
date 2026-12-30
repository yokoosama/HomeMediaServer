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
    await new ReleaseWorker(root, docker, shutdown.Token).RunAsync();
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
}
return 0;
