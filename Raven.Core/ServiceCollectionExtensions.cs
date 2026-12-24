using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Raven.Core.AutoUpdate;
using Raven.Core.Catalog;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Core.Updates;

namespace Raven.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Raven.Core services. The host must also register <see cref="ILanguageOverride"/>,
    /// <see cref="IPackageRegistrationState"/> and <see cref="IDownloadRecordStore"/> (their
    /// implementations are host-specific) and logging.
    /// A <see cref="RavenPaths"/> registered before this call replaces the default locations.
    /// </summary>
    /// <param name="settingsAccess">A process that doesn't own <c>LocalSettings.json</c> registers it read-only.</param>
    public static IServiceCollection AddRavenCore(
        this IServiceCollection services,
        SettingsAccess settingsAccess = SettingsAccess.ReadWrite)
    {
        services.AddOptions();
        services.TryAddSingleton(_ => new RavenPaths());
        services.TryAddSingleton(TimeProvider.System);
        services
            .AddOptions<PackageDownloaderOptions>()
            .PostConfigure<RavenPaths>((options, paths) =>
            {
                if (string.IsNullOrWhiteSpace(options.DownloadsRoot))
                    options.DownloadsRoot = paths.DownloadsDirectory;
            });

        // Settings
        services.AddSingleton<ISettingsStore>(sp => new SettingsStore(
            sp.GetRequiredService<RavenPaths>().LocalSettingsFile,
            readOnly: settingsAccess == SettingsAccess.ReadOnly));
        services.AddSingleton<IArchitectureSelectorService, ArchitectureSelectorService>();
        services.AddSingleton<ILocaleService, LocaleService>();
        services.AddSingleton<IProxyService, ProxyService>();
        services.AddSingleton<NotificationSettingsService>();
        services.AddSingleton<SideloadingCheckService>();
        services.AddSingleton<ShellLauncher>();

        // Installed apps
        services.AddSingleton<IInstalledPackages, InstalledPackages>();
        services.AddSingleton<Win32AppDiscovery>();
        services.AddSingleton<PackagedAppLauncher>();

        // Store queries
        services.AddSingleton<Fe3CatalogClient>();
        services.AddSingleton<IStoreVersionLookup>(sp => sp.GetRequiredService<Fe3CatalogClient>());
        services.AddSingleton<UpdateDetector>();
        services.AddSingleton<DownloadUrlResolver>();
        services.AddSingleton<IDownloadUrlResolver>(sp => sp.GetRequiredService<DownloadUrlResolver>());
        services.AddSingleton<ProductCache>();
        services.AddSingleton<StoreCatalogService>();
        services.AddSingleton<StoreSearchService>();
        services.AddSingleton<UpdateChecker>();
        services.AddSingleton<SelfUpdateFiles>();

        // Automatic updates (the host registers the runner and its IAutoUpdateJobs)
        services.AddSingleton<AutoUpdateHandoverStore>();

        // Download / install pipeline (the host registers IDownloadRecordStore)
        services.AddSingleton<DownloadPlanner>();
        services.AddSingleton<FileFetcher>();
        services.AddSingleton<IPackageDownloader, PackageDownloader>();
        services.AddSingleton<PackageDeployer>();
        services.AddSingleton<IPackageInstaller, MsixPackageInstaller>();
        services.AddSingleton<PackageExtractor>();
        services.AddSingleton<ShortcutService>();
        services.AddSingleton<LooseAppRegistrar>();
        services.AddSingleton<CustomAppPackageInstaller>();
        services.AddSingleton<PackageJobRunner>();

        return services;
    }
}
