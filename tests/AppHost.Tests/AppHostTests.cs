using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeMediaServer.AppHost.Tests;

public sealed class AppHostTests
{
    [Fact]
    public async Task ModelsAllMediaStackContainers()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.HomeMediaServer_AppHost>();
        await using var app = await builder.BuildAsync();

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        string[] expected =
        [
            "bazarr", "byparr", "dashboard", "flaresolverr", "grafana", "jellyfin", "jellyseerr", "prowlarr",
            "qbittorrent", "radarr", "release-worker", "setup", "sonarr", "updater", "worker-refresh"
        ];
        var containers = model.Resources.OfType<ContainerResource>().OrderBy(resource => resource.Name, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, containers.Select(resource => resource.Name));
        Assert.All(containers, resource =>
        {
            if (resource.Name is "release-worker" or "updater" or "setup")
            {
                Assert.Single(resource.Annotations.OfType<DockerfileBuildAnnotation>());
                return;
            }
            var image = Assert.Single(resource.Annotations.OfType<ContainerImageAnnotation>());
            Assert.False(string.IsNullOrWhiteSpace(image.Image));
            Assert.False(string.IsNullOrWhiteSpace(image.Tag));
        });
    }
}
