using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        // Installed apps
        services.AddSingleton<IInstalledPackages, InstalledPackages>();

        // Store queries
        services.AddSingleton<VersionCheckService>();
        services.AddSingleton<IStoreVersionLookup>(sp => sp.GetRequiredService<VersionCheckService>());
        services.AddSingleton<UpdateDetector>();
        services.AddSingleton<DownloadUrlResolver>();
        services.AddSingleton<IDownloadUrlResolver>(sp => sp.GetRequiredService<DownloadUrlResolver>());
        services.AddSingleton<StoreCatalogService>();
        services.AddSingleton<UpdateChecker>();

        // Download / install pipeline (the host registers IDownloadRecordStore)
        services.AddSingleton<IPackageDownloader, PackageDownloader>();
        services.AddSingleton<IPackageInstaller, MsixPackageInstaller>();
        services.AddSingleton<PackageJobRunner>();

        return services;
    }
}
