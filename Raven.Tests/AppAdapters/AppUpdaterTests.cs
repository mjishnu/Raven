using Microsoft.Extensions.Logging.Abstractions;
using Raven.Services;

namespace Raven.Tests.AppAdapters;

public sealed class AppUpdaterTests
{
    [Theory]
    [InlineData(ProxyMode.System, true)]
    [InlineData(ProxyMode.None, false)]
    public void InactiveProxyFieldsAreNotForwarded(ProxyMode mode, bool useProxy)
    {
        var captured = AppUpdater.CaptureProxy(new(mode, "http://unused.proxy:8080", "unused-user", "unused-password"));

        Assert.Equal(useProxy, captured.UseProxy);
        Assert.Null(captured.Address);
        Assert.Null(captured.Username);
        Assert.Null(captured.Password);
    }

    [Fact]
    public void CustomProxyRouteAndCredentialsAreCapturedForTheHelper()
    {
        var captured = AppUpdater.CaptureProxy(new(ProxyMode.Custom, "socks5://proxy.example:1080", "dummy-user", "dummy-password"));

        Assert.True(captured.UseProxy);
        Assert.Equal("socks5://proxy.example:1080", captured.Address);
        Assert.Equal("dummy-user", captured.Username);
        Assert.Equal("dummy-password", captured.Password);
        Assert.DoesNotContain("dummy-password", captured.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenamedLocation_BlocksUpdateBeforeDownloading()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        using var client = new HttpClient();
        var options = new SelfUpdateOptions { ApplicationDirectory = fixture.Root, WorkspaceRoot = fixture.DirectoryPath("staging") };
        var proxy = new ProxyService(new Raven.Tests.Settings.MemorySettingsStore(), NullLogger<ProxyService>.Instance);
        var service = new AppUpdater(new GitHubUpdaterService(client, options, NullLogger<GitHubUpdaterService>.Instance, new SelfUpdateFiles()), options, proxy);
        Assert.True(service.IsUnsupportedLocation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartUpdateAsync(
            new GitHubReleaseInfo("v2", new Version(2, 0), new Version(1, 0), "app.zip", "https://example.invalid"), null,
            TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFileSystemEntries(options.WorkspaceRoot));
    }
}
