using System.Text;
using System.Text.Json;

namespace HomeMediaServer.Setup;

internal sealed class SetupLog(StreamWriter writer) : IDisposable
{
    internal static SetupLog? Open(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }
        try
        {
            var now = DateTime.UtcNow;
            foreach (var file in Directory.EnumerateFiles(directory, "setup-*.jsonl"))
            {
                if (File.GetLastWriteTimeUtc(file) < now.AddDays(-14))
                {
                    File.Delete(file);
                }
            }

            var path = Path.Combine(directory, $"setup-{now:yyyyMMdd}-{Guid.NewGuid():N}.jsonl");
            var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            return new SetupLog(new StreamWriter(stream) { AutoFlush = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not open the setup log: {error.Message}");
            return null;
        }
    }

    internal TextWriter Mirror(TextWriter console) => new MirrorWriter(console, this);

    internal void Write(string message)
    {
        try
        {
            writer.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, message }));
        }
        catch (IOException)
        {
            // Console output and the setup result are still available if the log volume is full.
        }
    }

    public void Dispose()
    {
        try
        {
            writer.Dispose();
        }
        catch (IOException)
        {
            // A log flush failure must not change the setup exit code.
        }
    }

    private sealed class MirrorWriter(TextWriter console, SetupLog log) : TextWriter
    {
        public override Encoding Encoding => console.Encoding;

        public override void WriteLine(string? value)
        {
            console.WriteLine(value);
            if (value is not null)
            {
                log.Write(value);
            }
        }
    }
}
