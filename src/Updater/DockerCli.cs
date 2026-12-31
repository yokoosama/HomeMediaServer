using System.ComponentModel;
using System.Diagnostics;

namespace HomeMediaServer.Updater;

internal sealed class DockerCli(string root, CancellationToken cancellationToken, bool logOutput = false, string? model = null)
{
    internal Task<DockerResult> ComposeAsync(params string[] args) => RunAsync(ComposeArguments(args));

    internal Task<DockerResult> CaptureComposeAsync(params string[] args) => RunAsync(ComposeArguments(args), capture: true);

    internal Task<string> RequireComposeAsync(string failure, params string[] args) =>
        RequireAsync(failure, ComposeArguments(args));

    internal Task<string> CaptureRequiredComposeAsync(string failure, params string[] args) =>
        RequireAsync(failure, ComposeArguments(args), capture: true);

    internal DockerCli WithModel(string path) => new(root, cancellationToken, logOutput, path);

    internal string[] ComposeArguments(string[] args)
    {
        if (model is not null)
        {
            return ["compose", "--env-file", "/dev/null", "-f", model, .. args];
        }

        List<string> command = ["compose"];
        foreach (var file in new[] { ".env.example", ".env" })
        {
            if (File.Exists(Path.Combine(root, file)))
            {
                command.AddRange(["--env-file", file]);
            }
        }
        command.AddRange(args);
        return [.. command];
    }

    internal async Task<string> RequireAsync(string failure, string[] args, bool capture = false)
    {
        var result = await RunAsync(args, capture);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{failure} Docker exit code: {result.ExitCode}. {result.Error.Trim()}");
        }
        return result.Output;
    }

    internal async Task<DockerResult> RunAsync(string[] args, bool capture = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var redirect = capture || logOutput;
        var info = new ProcessStartInfo("docker")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException("Could not start Docker. Make sure the docker command is on PATH.", error);
        }

        var stdout = redirect ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
        var stderr = redirect ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        try
        {
            await process.WaitForExitAsync(cancellationToken);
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

        var output = await stdout;
        var errors = await stderr;
        if (logOutput && !capture)
        {
            Console.Write(output);
            Console.Error.Write(errors);
        }
        return new DockerResult(process.ExitCode, output, errors);
    }
}

internal sealed record DockerResult(int ExitCode, string Output, string Error);
