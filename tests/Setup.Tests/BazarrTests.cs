using System.Net;
using System.Text.Json.Nodes;
using HomeMediaServer.Setup;
using Xunit;

namespace HomeMediaServer.Setup.Tests;

public sealed class BazarrTests
{
    [Fact]
    public void RetriesTransientFailuresAndKeepsVerifiedServices()
    {
        var attempts = 0;
        var waits = 0;
        Bazarr.VerifyConnections(["radarr", "sonarr"], () => ++attempts switch
        {
            1 => throw new TimeoutException(),
            2 => JsonNode.Parse("""{"data":{"radarr_version":"7.0.3.10918","sonarr_version":"unknown"}}"""),
            3 => JsonNode.Parse("""{"data":{"radarr_version":"unknown","sonarr_version":"4.0.20.3014"}}"""),
            _ => throw new InvalidOperationException("Unexpected attempt.")
        }, () => waits++);

        Assert.Equal(3, attempts);
        Assert.Equal(2, waits);
    }

    [Fact]
    public void ReportsOnlyUnverifiedServicesWhenAttemptsAreExhausted()
    {
        var attempts = 0;
        var waits = 0;
        var error = Assert.Throws<InvalidOperationException>(() => Bazarr.VerifyConnections(["radarr", "sonarr"], () =>
        {
            attempts++;
            return JsonNode.Parse("""{"data":{"radarr_version":"unknown","sonarr_version":"4.0.20.3014"}}""");
        }, () => waits++));

        Assert.Equal(5, attempts);
        Assert.Equal(4, waits);
        Assert.Contains("connection to radarr after 5 attempts", error.Message);
    }

    [Fact]
    public void DoesNotRetryAnAuthenticationError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Bazarr.VerifyConnections(["radarr", "sonarr"],
            () => throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized),
            () => throw new InvalidOperationException("Unexpected retry.")));

        Assert.Contains("radarr, sonarr: HTTP 401", error.Message);
    }
}
