using Microsoft.Extensions.Logging.Abstractions;
using Raven.Services;

namespace Raven.Tests.AppAdapters;

public sealed class AppUpdaterTests
{
    [Fact]
    public async Task RenamedLocation_BlocksUpdateBeforeDownloading()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        using var client = new HttpClient();
        var options = new SelfUpdateOptions { ApplicationDirectory = fixture.Root, WorkspaceRoot = fixture.DirectoryPath("staging") };
        var service = new AppUpdater(new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles()), options);
        Assert.True(service.IsUnsupportedLocation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartUpdateAsync(
            new GitHubReleaseInfo("v2", new Version(2, 0), new Version(1, 0), "app.zip", "https://example.invalid"), null,
            TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFileSystemEntries(options.WorkspaceRoot));
    }
}
