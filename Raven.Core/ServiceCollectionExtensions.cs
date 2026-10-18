using Microsoft.Extensions.DependencyInjection;
using Raven.Core.Catalog;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using Raven.Core.Settings;
using Raven.Core.Updates;

namespace Raven.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Raven.Core services. The host must also register <see cref="ILocaleService"/>
    /// and <see cref="IDownloadRecordStore"/> (their implementations are host-specific) and logging.
    /// </summary>
    public static IServiceCollection AddRavenCore(this IServiceCollection services)
    {
        services.AddOptions();

        // Settings
        services.AddSingleton<ILocalSettingsService, LocalSettingsService>();
        services.AddSingleton<IArchitectureSelectorService, ArchitectureSelectorService>();

        // Store queries
        services.AddSingleton<VersionCheckService>();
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
