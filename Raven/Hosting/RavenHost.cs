using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Core;
using Raven.Core.Platform;

namespace Raven.Hosting;

public static partial class RavenHost
{
    public static HostApplicationBuilder CreateBuilder(RavenPaths paths)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new() { ContentRootPath = AppContext.BaseDirectory });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }));
        builder.Services.AddSingleton(paths);
        builder.Services.AddRavenCore();
        return builder;
    }

    // Phase 4 headless registration seam: AddRavenHeadless belongs here.
    // Intentionally empty until the headless mode is implemented in Phase 4.
}
