using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Services;
using Serilog;

namespace Raven.Hosting;

public static partial class RavenHost
{
    /// <summary>
    /// The windowless host of <c>--background-update</c>: the owner services on a dispatcher queue of their
    /// own, no UI services, read-only settings.
    /// </summary>
    public static IHost BuildHeadless(DispatcherQueue dispatcher)
    {
        var paths = new RavenPaths();
        var builder = CreateBuilder(paths, SettingsAccess.ReadOnly);
        builder.Services.AddSerilog((_, configuration) => RavenLogging.Configure(configuration, paths, "Background"));
        builder.Services.AddRavenOwner(new UiDispatcher(dispatcher), paths);
        builder.Services.AddSingleton<ILanguageOverride, LanguageOverride>();
        builder.Services.AddSingleton<IPackageRegistrationState, PackageRegistrationState>();
        builder.Services.AddSingleton<ILocalizer, ResourceLocalizer>();
        builder.Services.AddSingleton<AppNotifications>();
        return builder.Build();
    }
}
