using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Tests.Jobs;
using Raven.Hosting;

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
