using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Settings;
using Raven.Core.Updates;
using Raven.Services;

namespace Raven.Hosting;

/// <summary>
/// The <c>--background-update</c> launch: one update pass in a process with no window, then exit. It
/// never registers the UI's single-instance key and never writes <c>LocalSettings.json</c> or
/// <c>Downloads.json</c>.
/// </summary>
internal static class BackgroundUpdate
{
    private static readonly TimeSpan InterlockCheckInterval = TimeSpan.FromSeconds(2);

    public static void Run()
    {
        // The self-updater is replacing Raven's files; leave it alone.
        if (IsSelfUpdateRunning())
            return;

        IHost? host = null;
        ILogger? logger = null;
        try
        {
            host = RavenHost.BuildHeadless();
            logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Raven.Hosting.BackgroundUpdate");
            CrashHandlers.InstallProcessHandlers(logger);

            using var cts = new CancellationTokenSource();
            // Declared after the source, so it is disposed first.
            using var timer = new Timer(_ => CancelIfSelfUpdateStarted(cts, logger), null, InterlockCheckInterval, InterlockCheckInterval);

            // No SynchronizationContext is installed, so the continuations run on the thread pool.
            var summary = RunAsync(host.Services, cts.Token).GetAwaiter().GetResult();
            if (summary is not null
                && AutoUpdateText.Notification(summary, host.Services.GetRequiredService<ILocalizer>()) is { } toast)
            {
                host.Services.GetRequiredService<AppNotifications>().ShowFromBackground(toast);
            }
        }
        catch (Exception error)
        {
            if (logger is null)
                Debug.WriteLine($"[Background] The host did not start: {error}");
            else
                logger.LogError(error, "Background update failed");
        }
        finally
        {
            try
            {
                host?.Dispose();
            }
            catch (Exception error)
            {
                // An unattended run must not end in a crash report over its own cleanup.
                logger?.LogWarning(error, "Couldn't dispose the background update host");
            }
            finally
            {
                Serilog.Log.CloseAndFlush();
            }
        }
    }

    private static async Task<AutoUpdateRunSummary?> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<IProxyService>().InitializeAsync();
        await services.GetRequiredService<ILocaleService>().InitializeAsync();
        await services.GetRequiredService<IArchitectureSelectorService>().InitializeAsync();
        return await services.GetRequiredService<AutoUpdateRunner>().RunOnceAsync(cancellationToken);
    }

    /// <summary>Runs on a thread-pool thread, where an exception would end the process.</summary>
    private static void CancelIfSelfUpdateStarted(CancellationTokenSource cts, ILogger? logger)
    {
        try
        {
            if (IsSelfUpdateRunning())
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The pass ended while this ran.
        }
        catch (Exception error)
        {
            // Cancel runs the token's callbacks, and one that throws comes back as an AggregateException.
            logger?.LogWarning(error, "Couldn't cancel the background update for the self-update");
        }
    }

    private static bool IsSelfUpdateRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(SelfUpdateFiles.InterlockName, out var mutex))
                return false;

            mutex.Dispose();
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or ArgumentException)
        {
            // Unauthorized: it exists but belongs to a process this one can't open, such as an elevated
            // updater. For any other failure the answer is unknown, and "running" is the safe one: this
            // run is skipped and the next scheduled run looks again.
            return true;
        }
    }
}
