using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Raven.Core;
using Raven.Core.AutoUpdate;
using Raven.Core.Downloads;
using Raven.Core.Persistence;
using Raven.Core.Platform;
using Raven.Core.Settings;

namespace Raven.Hosting;

public static partial class RavenHost
{
    /// <param name="settingsAccess">A process that doesn't own <c>LocalSettings.json</c> opens it read-only.</param>
    public static HostApplicationBuilder CreateBuilder(RavenPaths paths, SettingsAccess settingsAccess = SettingsAccess.ReadWrite)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new() { ContentRootPath = AppContext.BaseDirectory });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }));
        builder.Services.AddSingleton(paths);
        builder.Services.AddRavenCore(settingsAccess);
        return builder;
    }

    /// <summary>Background-run registrations that need no Windows App SDK.</summary>
    public static IServiceCollection AddRavenHeadless(this IServiceCollection services, RavenPaths paths)
    {
        // A run keeps its downloads apart from the user's, in a folder it empties around each run.
        services.Configure<PackageDownloaderOptions>(options => options.DownloadsRoot = paths.AutoUpdateDownloadsDirectory);
        services.AddSingleton<IDownloadRecordStore, InMemoryDownloadRecordStore>();
        services.AddSingleton<IDeviceConditions, DeviceConditions>();
        services.AddSingleton<IPersistentListStore<AutoUpdateRunSummary>>(_ =>
            new PersistentListStore<AutoUpdateRunSummary>(paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo));
        services.AddSingleton<AutoUpdateRunner>();
        return services;
    }
}
