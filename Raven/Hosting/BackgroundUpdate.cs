using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Settings;
using Raven.Core.Updates;
using Raven.Services;

namespace Raven.Hosting;

/// <summary>
/// The <c>--background-update</c> launch that took the owner lock: one update pass as the headless owner of
/// <c>Downloads.json</c>, with no window, then exit. A UI launch asks it to hand over, and it stops the pass,
/// saves its downloads and releases the lock. It never registers the UI's single-instance key and never
/// writes <c>LocalSettings.json</c>.
/// </summary>
internal static class BackgroundUpdate
{
    private static readonly TimeSpan InterlockCheckInterval = TimeSpan.FromSeconds(2);

    /// <param name="guard">
    /// The owner lock, taken on this thread and released on it before the marker. Released after the marker,
    /// a UI launch in the gap would see the lock held with no marker and report a duplicate instance.
    /// </param>
    public static void Run(IDisposable guard, OwnerSignals signals)
    {
        IDisposable? marker = null;
        DispatcherQueueController? queue = null;
        IHost? host = null;
        DownloadManagerService? downloads = null;
        ILogger? logger = null;
        try
        {
            // A UI only signals after it sees a marker, so a signal already set was meant for an earlier owner.
            signals.HandoverRequested.WaitOne(0);
            // Held first, so a UI launch in the meantime sees a headless owner and asks it to hand over.
            marker = signals.HoldBackgroundMarker();
            queue = DispatcherQueueController.CreateOnDedicatedThread();
            host = RavenHost.BuildHeadless(queue.DispatcherQueue);
            logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Raven.Hosting.BackgroundUpdate");
            CrashHandlers.InstallProcessHandlers(logger);

            downloads = host.Services.GetRequiredService<DownloadManagerService>();
            RunOnQueueAsync(queue.DispatcherQueue, downloads.InitializeAsync).GetAwaiter().GetResult();

            using var selfUpdateCts = new CancellationTokenSource();
            using var handoverCts = new CancellationTokenSource();
            var handoverWait = ThreadPool.RegisterWaitForSingleObject(
                signals.HandoverRequested,
                (_, _) => CancelSafely(handoverCts, logger, "handover"),
                null, Timeout.Infinite, executeOnlyOnce: true);
            AutoUpdateRunSummary? summary;
            try
            {
                // Declared after the sources, so it is disposed first.
                using var timer = new Timer(
                    _ => CancelIfSelfUpdateStarted(selfUpdateCts, logger),
                    null, InterlockCheckInterval, InterlockCheckInterval);

                // No SynchronizationContext is installed here, so the continuations run on the thread pool.
                summary = RunAsync(host.Services, selfUpdateCts.Token, handoverCts.Token).GetAwaiter().GetResult();
            }
            finally
            {
                handoverWait.Unregister(null);
            }

            // A handed-over pass is finished by the UI owner, which records and reports it.
            if (summary is { Outcome: not AutoUpdateOutcome.HandedOver }
                && host.Services.GetRequiredService<NotificationSettingsService>().Current.AutomaticUpdates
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
            // An unattended run must not end in a crash report over its own cleanup.
            try
            {
                if (downloads is not null && queue is not null)
                    RunOnQueueAsync(queue.DispatcherQueue, downloads.FlushAsync).GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Couldn't save the downloads of the background update");
            }
            try
            {
                host?.Dispose();
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Couldn't dispose the background update host");
            }
            try
            {
                queue?.ShutdownQueueAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Couldn't shut down the background update's dispatcher queue");
            }
            try
            {
                guard.Dispose();
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Couldn't release the owner lock of the background update");
            }
            try
            {
                marker?.Dispose();
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Couldn't release the background owner marker");
            }
            Serilog.Log.CloseAndFlush();
        }
    }

    private static async Task<AutoUpdateRunSummary?> RunAsync(
        IServiceProvider services, CancellationToken cancellationToken, CancellationToken handover)
    {
        await services.GetRequiredService<IProxyService>().InitializeAsync();
        await services.GetRequiredService<ILocaleService>().InitializeAsync();
        await services.GetRequiredService<IArchitectureSelectorService>().InitializeAsync();
        await services.GetRequiredService<NotificationSettingsService>().InitializeAsync();
        return await services.GetRequiredService<AutoUpdateRunner>().RunOnceAsync(cancellationToken, handover);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the queue's thread, with that queue as the thread's synchronization
    /// context, so the downloads' observable state is only touched there. Queued after any pending updates.
    /// </summary>
    private static Task RunOnQueueAsync(DispatcherQueue queue, Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
                    await work();
                    done.SetResult();
                }
                catch (Exception error)
                {
                    done.SetException(error);
                }
            }))
        {
            done.SetException(new InvalidOperationException("The dispatcher queue has shut down."));
        }
        return done.Task;
    }

    private static void CancelIfSelfUpdateStarted(CancellationTokenSource cts, ILogger? logger) =>
        CancelSafely(cts, logger, "self-update", SelfUpdateFiles.IsUpdateActive);

    /// <summary>Runs on a thread-pool thread, where an exception would end the process.</summary>
    private static void CancelSafely(CancellationTokenSource cts, ILogger? logger, string reason, Func<bool>? when = null)
    {
        try
        {
            if (when?.Invoke() != false)
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The pass ended while this ran.
        }
        catch (Exception error)
        {
            // Cancel runs the token's callbacks, and one that throws comes back as an AggregateException.
            logger?.LogWarning(error, "Couldn't cancel the background update for the {Reason}", reason);
        }
    }
}
