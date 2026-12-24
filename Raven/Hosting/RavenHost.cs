using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Contracts.Services;
using Raven.Core;
using Raven.Core.AutoUpdate;
using Raven.Core.Downloads;
using Raven.Core.Persistence;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Services;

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

    /// <summary>
    /// What the owner process needs, whether it is the UI or the headless one: <c>Downloads.json</c>
    /// through <see cref="DownloadManagerService"/>, the shared job slots and auto-update passes.
    /// </summary>
    public static IServiceCollection AddRavenOwner(this IServiceCollection services, IUiDispatcher dispatcher, RavenPaths paths)
    {
        services.AddSingleton(dispatcher);
        services.AddSingleton<IPersistentListStore<DownloadRecord>>(_ =>
            new PersistentListStore<DownloadRecord>(paths.DownloadsFile, DownloadRecord.JsonTypeInfo));
        services.AddSingleton<DownloadManagerService>();
        services.AddSingleton<IDownloadRecordStore>(sp => sp.GetRequiredService<DownloadManagerService>());
        services.AddSingleton<JobSlots>();
        services.AddSingleton<IAutoUpdateJobs, AutoUpdateJobs>();
        services.AddSingleton<AutoUpdateHandoverStore>();
        services.AddSingleton<IDeviceConditions, DeviceConditions>();
        services.AddSingleton<AutoUpdateRunner>();
        return services;
    }
}
