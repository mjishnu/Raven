using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Tests.Settings;
using Raven.Services;

namespace Raven.Tests.AppAdapters;

public sealed class AppUpdateServiceTests
{
    private sealed class Updater : IAppUpdater
    {
        public int Checks { get; private set; }
        public Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken)
        {
            Checks++;
            return Task.FromResult(new GitHubReleaseInfo("v2", new Version(2, 0), new Version(1, 0), "app.zip", "https://example.invalid"));
        }
        public Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A startup check must never start the updater");
    }

    [Fact]
    public async Task SuccessfulStartupCheck_IsThrottledForTheNextLaunch()
    {
        var updater = new Updater();
        var model = new AppUpdateService(updater, new MemorySettingsStore(), TimeProvider.System, NullLogger<AppUpdateService>.Instance);
        Assert.NotNull(await model.GetStartupReleaseAsync());
        Assert.Null(await model.GetStartupReleaseAsync());
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task DisabledStartupPreference_SkipsTheCheck()
    {
        var updater = new Updater();
        var settings = new MemorySettingsStore();
        await settings.SetAsync(RavenSettings.CheckForAppUpdatesOnStartup, false);
        var model = new AppUpdateService(updater, settings, TimeProvider.System, NullLogger<AppUpdateService>.Instance);
        Assert.Null(await model.GetStartupReleaseAsync());
        Assert.Equal(0, updater.Checks);
    }
}
