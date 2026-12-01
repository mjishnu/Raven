using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Tests.Jobs;
using Raven.Hosting;
using Raven.Services;

namespace Raven.Tests.AppAdapters;

public class RavenHostTests
{
    [Fact]
    public void SharedRegistrations_ResolveWithoutWinUi()
    {
        var paths = new RavenPaths(@"C:\raven-host-tests", @"C:\raven-host-tests\scratch");
        var builder = RavenHost.CreateBuilder(paths);
        AddPlatformBoundaries(builder.Services);
        using var host = builder.Build();

        Assert.Same(paths, host.Services.GetRequiredService<RavenPaths>());
        Assert.Equal(AppContext.BaseDirectory, host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        Assert.IsType<PackageJobRunner>(host.Services.GetRequiredService<PackageJobRunner>());
        Assert.IsType<StoreCatalogService>(host.Services.GetRequiredService<StoreCatalogService>());
        Assert.IsType<StoreSearchService>(host.Services.GetRequiredService<StoreSearchService>());
        Assert.IsType<UpdateChecker>(host.Services.GetRequiredService<UpdateChecker>());
    }

    [Fact]
    public void MissingPlatformBoundary_FailsWhenBuildingTheHost()
    {
        var builder = RavenHost.CreateBuilder(new RavenPaths());

        var error = Assert.Throws<AggregateException>(() => builder.Build());

        Assert.Contains(nameof(IDownloadRecordStore), error.ToString(), StringComparison.Ordinal);
        Assert.Contains(nameof(ILanguageOverride), error.ToString(), StringComparison.Ordinal);
        Assert.Contains(nameof(IPackageRegistrationState), error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SingletonDependingOnAScope_FailsWhenBuildingTheHost()
    {
        var builder = RavenHost.CreateBuilder(new RavenPaths());
        AddPlatformBoundaries(builder.Services);
        builder.Services.AddScoped<ScopedDependency>();
        builder.Services.AddSingleton<InvalidSingleton>();

        var error = Assert.Throws<AggregateException>(() => builder.Build());

        Assert.Contains(nameof(ScopedDependency), error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headless_ResolvesOwnerServices()
    {
        var controller = DispatcherQueueController.CreateOnDedicatedThread();
        var root = Path.Combine(Path.GetTempPath(), "raven-host-tests-" + Guid.NewGuid().ToString("N"));
        var paths = new RavenPaths(root, root);
        try
        {
            var builder = RavenHost.CreateBuilder(paths, SettingsAccess.ReadOnly);
            builder.Services.AddRavenOwner(new UiDispatcher(controller.DispatcherQueue), paths);
            builder.Services.AddSingleton<ILanguageOverride, Settings.RecordingLanguageOverride>();
            builder.Services.AddSingleton<IPackageRegistrationState, Updates.FakeRegistrationState>();
            builder.Services.AddSingleton<ILocalizer>(TestLocalizer.Instance);
            // ValidateOnBuild resolves every registration's dependencies here.
            using var host = builder.Build();

            var downloads = host.Services.GetRequiredService<DownloadManagerService>();
            Assert.Same(downloads, host.Services.GetRequiredService<IDownloadRecordStore>());
            Assert.IsType<AutoUpdateJobs>(host.Services.GetRequiredService<IAutoUpdateJobs>());
            Assert.IsType<AutoUpdateRunner>(host.Services.GetRequiredService<AutoUpdateRunner>());
            Assert.Equal(
                paths.DownloadsDirectory,
                host.Services.GetRequiredService<IOptions<PackageDownloaderOptions>>().Value.DownloadsRoot);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.Services.GetRequiredService<ISettingsStore>().SetAsync(RavenSettings.Theme, "Dark"));
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            await controller.ShutdownQueueAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void AddPlatformBoundaries(IServiceCollection services)
    {
        services.AddSingleton<ILanguageOverride, Settings.RecordingLanguageOverride>();
        services.AddSingleton<IPackageRegistrationState, Updates.FakeRegistrationState>();
        services.AddSingleton<IDownloadRecordStore, MemoryRecordStore>();
    }

    public sealed class ScopedDependency;

    public sealed class InvalidSingleton(ScopedDependency dependency)
    {
        public ScopedDependency Dependency { get; } = dependency;
    }
}
