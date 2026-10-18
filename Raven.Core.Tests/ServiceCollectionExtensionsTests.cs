using Microsoft.Extensions.DependencyInjection;
using Raven.Core.Catalog;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using Raven.Core.Settings;
using Raven.Core.Tests.Jobs;
using Raven.Core.Updates;

namespace Raven.Core.Tests;

public class ServiceCollectionExtensionsTests
{
    private static ServiceProvider BuildProvider() =>
        new ServiceCollection()
            .AddLogging()
            .AddRavenCore()
            .AddSingleton<IDownloadRecordStore, MemoryRecordStore>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    [Fact]
    public void AddRavenCore_ResolvesSettingsServices()
    {
        using var provider = BuildProvider();
        Assert.IsType<LocalSettingsService>(provider.GetRequiredService<ILocalSettingsService>());
        Assert.IsType<ArchitectureSelectorService>(provider.GetRequiredService<IArchitectureSelectorService>());
    }

    [Fact]
    public void AddRavenCore_ResolvesStoreServicesAsSingletons()
    {
        using var provider = BuildProvider();
        Assert.Same(provider.GetRequiredService<VersionCheckService>(), provider.GetRequiredService<VersionCheckService>());
        Assert.Same(provider.GetRequiredService<DownloadUrlResolver>(), provider.GetRequiredService<IDownloadUrlResolver>());
        Assert.Same(provider.GetRequiredService<StoreCatalogService>(), provider.GetRequiredService<StoreCatalogService>());
        Assert.Same(provider.GetRequiredService<UpdateChecker>(), provider.GetRequiredService<UpdateChecker>());
    }

    [Fact]
    public void AddRavenCore_ResolvesThePipeline_GivenAHostRecordStore()
    {
        using var provider = BuildProvider();
        Assert.IsType<PackageDownloader>(provider.GetRequiredService<IPackageDownloader>());
        Assert.IsType<MsixPackageInstaller>(provider.GetRequiredService<IPackageInstaller>());
        Assert.Same(provider.GetRequiredService<PackageJobRunner>(), provider.GetRequiredService<PackageJobRunner>());
    }
}
