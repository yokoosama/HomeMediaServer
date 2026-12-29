using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace HomeMediaServer.Launcher;

internal sealed class DockerCli(string root, CancellationToken cancellationToken, bool logOutput = false)
{
    internal async Task WaitForLinuxEngineAsync(bool unattended)
    {
        await RequireAsync("Docker Compose is required. Install Docker with the Compose plugin.",
            ["compose", "version"], capture: true);
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            var result = await RunAsync(["info", "--format", "{{.OSType}}"], capture: true);
            if (result.ExitCode == 0)
            {
                if (result.Output.Trim() != "linux")
                {
                    throw new InvalidOperationException("Switch Docker to Linux containers and run the launcher again.");
                }
                return;
            }

            if (!unattended || DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException($"Could not connect to Docker. Start the Docker engine and retry. {result.Error.Trim()}");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }
    }

    internal async Task<JsonObject> ConfigAsync(string? profile = null)
    {
        string[] options = profile is null ? [] : ["--profile", profile];
        var json = await RequireAsync("Could not read Compose configuration.",
            ["compose", .. options, "config", "--format", "json"], capture: true);
        return JsonNode.Parse(json)!.AsObject();
    }

    internal Task<DockerResult> ComposeAsync(params string[] args) => RunAsync(["compose", .. args]);

    internal Task<DockerResult> CaptureComposeAsync(params string[] args) => RunAsync(["compose", .. args], capture: true);

    internal Task<string> RequireComposeAsync(string failure, params string[] args) =>
        RequireAsync(failure, ["compose", .. args]);

    internal Task<string> CaptureRequiredComposeAsync(string failure, params string[] args) =>
        RequireAsync(failure, ["compose", .. args], capture: true);

    internal async Task<string> RequireAsync(string failure, string[] args, bool capture = false,
        KeyValuePair<string, string>? environment = null)
    {
        var result = await RunAsync(args, capture, environment);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{failure} Docker exit code: {result.ExitCode}. {result.Error.Trim()}");
        }
        return result.Output;
    }

    internal async Task<DockerResult> RunAsync(string[] args, bool capture = false,
        KeyValuePair<string, string>? environment = null)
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
        if (environment is { } variable)
        {
            info.Environment[variable.Key] = variable.Value;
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
