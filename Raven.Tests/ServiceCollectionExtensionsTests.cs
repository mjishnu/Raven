using Raven.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Raven.Core.Catalog;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Tests.Jobs;
using Raven.Core.Updates;

namespace Raven.Tests;

public class ServiceCollectionExtensionsTests
{
    private static ServiceProvider BuildProvider(
        Action<IServiceCollection>? before = null,
        SettingsAccess settingsAccess = SettingsAccess.ReadWrite)
    {
        var services = new ServiceCollection();
        before?.Invoke(services);
        return services
            .AddLogging()
            .AddRavenCore(settingsAccess)
            .AddSingleton<ILanguageOverride, Settings.RecordingLanguageOverride>()
            .AddSingleton<Core.Packages.IPackageRegistrationState, Updates.FakeRegistrationState>()
            .AddSingleton<IDownloadRecordStore, MemoryRecordStore>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public void DownloadsGoToTheRavenPathsDownloadsFolder_ByDefault()
    {
        var paths = new RavenPaths(@"C:\data\Raven", @"C:\temp\Raven");
        using var provider = BuildProvider(s => s.AddSingleton(paths));

        Assert.Same(paths, provider.GetRequiredService<RavenPaths>());
        Assert.Equal(paths.DownloadsDirectory, provider.GetRequiredService<IOptions<PackageDownloaderOptions>>().Value.DownloadsRoot);
    }

    [Fact]
    public async Task ReadOnlySettings_NeverWriteTheFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-tests-" + Guid.NewGuid().ToString("N"));
        var paths = new RavenPaths(root, root);
        using var provider = BuildProvider(s => s.AddSingleton(paths), SettingsAccess.ReadOnly);
        var settings = provider.GetRequiredService<ISettingsStore>();

        Assert.Null(await settings.GetAsync(RavenSettings.Market));
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.SetAsync(RavenSettings.Market, "GB"));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void AConfiguredDownloadsRoot_Wins()
    {
        using var provider = BuildProvider(s => s.Configure<PackageDownloaderOptions>(o => o.DownloadsRoot = @"D:\Downloads"));

        Assert.Equal(@"D:\Downloads", provider.GetRequiredService<IOptions<PackageDownloaderOptions>>().Value.DownloadsRoot);
    }

    [Fact]
    public void AddRavenCore_ResolvesSettingsServices()
    {
        using var provider = BuildProvider();
        Assert.IsType<SettingsStore>(provider.GetRequiredService<ISettingsStore>());
        Assert.IsType<ArchitectureSelectorService>(provider.GetRequiredService<IArchitectureSelectorService>());
        Assert.IsType<LocaleService>(provider.GetRequiredService<ILocaleService>());
    }

    [Fact]
    public void AddRavenCore_ResolvesStoreServicesAsSingletons()
    {
        using var provider = BuildProvider();
        Assert.Same(provider.GetRequiredService<Fe3CatalogClient>(), provider.GetRequiredService<Fe3CatalogClient>());
        Assert.Same(provider.GetRequiredService<DownloadUrlResolver>(), provider.GetRequiredService<IDownloadUrlResolver>());
        Assert.Same(provider.GetRequiredService<StoreCatalogService>(), provider.GetRequiredService<StoreCatalogService>());
        Assert.Same(provider.GetRequiredService<StoreSearchService>(), provider.GetRequiredService<StoreSearchService>());
        Assert.Same(provider.GetRequiredService<UpdateChecker>(), provider.GetRequiredService<UpdateChecker>());
        Assert.Same(provider.GetRequiredService<Fe3CatalogClient>(), provider.GetRequiredService<IStoreVersionLookup>());
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public void AddRavenCore_ResolvesThePipeline_GivenAHostRecordStore()
    {
        using var provider = BuildProvider();
        Assert.IsType<PackageDownloader>(provider.GetRequiredService<IPackageDownloader>());
        Assert.IsType<MsixPackageInstaller>(provider.GetRequiredService<IPackageInstaller>());
        Assert.Same(provider.GetRequiredService<CustomAppPackageInstaller>(), provider.GetRequiredService<CustomAppPackageInstaller>());
        Assert.IsType<Core.Packages.InstalledPackages>(provider.GetRequiredService<Core.Packages.IInstalledPackages>());
        Assert.Same(provider.GetRequiredService<PackageJobRunner>(), provider.GetRequiredService<PackageJobRunner>());
    }
}
