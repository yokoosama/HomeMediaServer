using System.Text.Json;
using Xunit;

namespace HomeMediaServer.Server.Tests;

public sealed class QueueProtocolTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("media-server-queue-").FullName;

    [Fact]
    public void ConfiguredPasswordWinsWithoutChangingTheStoredPassword()
    {
        File.WriteAllText(Path.Combine(root, "updater-password"), "previous");
        Assert.Equal("owner-password", QueueProtocol.LoadPassword(root, "owner-password"));
        Assert.Equal("previous", File.ReadAllText(Path.Combine(root, "updater-password")));
    }

    [Fact]
    public void GeneratesAndPersistsAPrivatePassword()
    {
        var password = QueueProtocol.LoadPassword(root, null);
        Assert.True(password.Length >= 32);
        Assert.Equal(password, QueueProtocol.LoadPassword(root, null));
        Assert.False(File.Exists(Path.Combine(root, ".env")));
        Assert.True(QueueProtocol.Authenticate(password, password));
        Assert.False(QueueProtocol.Authenticate(password, "different"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(root, "updater-password")));
    }

    [Fact]
    public void StatusHidesBackupsAndMarksExpiredWorkerOffline()
    {
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(Path.Combine(root, "status.json"), JsonSerializer.Serialize(new
        {
            state = "idle", heartbeat = now.ToUnixTimeSeconds(), backups = new[] { "jellyfin-backup-20260102030405.zip" }
        }));
        Assert.Null(QueueProtocol.Status(root, now, false)["backups"]);
        Assert.Single(QueueProtocol.Status(root, now, true)["backups"]!.AsArray());
        Assert.Equal("offline", (string?)QueueProtocol.Status(root, now.AddMinutes(1), true)["state"]);
        File.WriteAllText(Path.Combine(root, "request"), "update");
        Assert.Equal("queued", (string?)QueueProtocol.Status(root, now, false)["state"]);
        Assert.Equal("release.update", (string?)QueueProtocol.Status(root, now, false)["operation"]);

        File.WriteAllText(Path.Combine(root, "status.json"), """{"state":"running","message":"Запускается sonarr."}""");
        Assert.Equal("release.update", (string?)QueueProtocol.Status(root, now, false)["operation"]);
        Assert.Equal("Запускается sonarr.", (string?)QueueProtocol.Status(root, now, false)["message"]);
        File.WriteAllText(Path.Combine(root, "request"), "backup");
        Assert.Equal("jellyfin.backup", (string?)QueueProtocol.Status(root, now, false)["operation"]);
    }

    [Theory]
    [InlineData("jellyfin-backup-20260102030405.zip", true)]
    [InlineData("../jellyfin-backup-20260102030405.zip", false)]
    [InlineData("jellyfin-backup-20260102030405.zip\n", false)]
    public void ValidatesArchiveNames(string value, bool expected) =>
        Assert.Equal(expected, QueueProtocol.ValidArchive(value));

    public void Dispose() => Directory.Delete(root, recursive: true);
}
