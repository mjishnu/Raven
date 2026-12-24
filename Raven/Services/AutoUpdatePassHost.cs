using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;

namespace Raven.Services;

/// <summary>
/// Runs auto-update passes in the UI owner: a pass a scheduled launch asks for, and the rest of a pass a
/// headless owner handed over. One at a time: a request while a pass or a resume runs is ignored, which
/// also keeps two passes from appending to history at once. A finished pass shows its toast only while
/// the window is hidden and the user wants it; an open window shows the result in Downloads and Settings.
/// </summary>
/// <param name="show">Shows a toast: AppNotifications.Show in the app.</param>
/// <param name="isWindowVisible">Called on any thread.</param>
public sealed partial class AutoUpdatePassHost(
    AutoUpdateRunner runner,
    Action<ToastContent> show,
    ILocalizer localizer,
    Func<bool> isWindowVisible,
    NotificationSettingsService notifications,
    ILogger<AutoUpdatePassHost> logger) : IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _pass;
    private RegisteredWaitHandle? _listening;
    private bool _stopped;

    /// <summary>Raised on any thread when a pass starts or ends.</summary>
    public event EventHandler? RunningChanged;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _pass is not null;
        }
    }

    /// <summary>Runs a pass each time <paramref name="passRequested"/> is signalled. Call once.</summary>
    public void Listen(WaitHandle passRequested)
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            _listening = ThreadPool.RegisterWaitForSingleObject(
                passRequested, (_, _) => _ = RunPassAsync(), null, Timeout.Infinite, executeOnlyOnce: false);
        }
    }

    /// <summary>
    /// Shutdown has begun: no signal or call starts a pass after this. A running pass goes on until cancelled.
    /// </summary>
    public void StopListening()
    {
        RegisteredWaitHandle? listening;
        lock (_gate)
        {
            _stopped = true;
            listening = _listening;
            _listening = null;
        }
        listening?.Unregister(null);
    }

    /// <summary>Runs one pass; does nothing while a pass runs or after <see cref="StopListening"/>.</summary>
    public Task RunPassAsync() => RunAsync(cancellationToken => runner.RunOnceAsync(cancellationToken));

    /// <summary>Finishes a pass a headless owner handed over; does nothing while a pass runs or after <see cref="StopListening"/>.</summary>
    public Task ResumeAsync(AutoUpdateHandover handover) =>
        RunAsync(async cancellationToken => await runner.ResumeAsync(handover, cancellationToken).ConfigureAwait(false));

    public void Cancel()
    {
        lock (_gate)
            _pass?.Cancel();
    }

    private async Task RunAsync(Func<CancellationToken, Task<AutoUpdateRunSummary?>> run)
    {
        var pass = new CancellationTokenSource();
        lock (_gate)
        {
            if (_stopped || _pass is not null)
            {
                pass.Dispose();
                if (_stopped)
                    logger.LogInformation("Raven is shutting down; the auto-update pass request is ignored");
                else
                    logger.LogInformation("An auto-update pass is already running; the request is ignored");
                return;
            }
            _pass = pass;
        }

        RaiseRunningChanged();
        try
        {
            var summary = await run(pass.Token).ConfigureAwait(false);
            if (summary is not null && notifications.Current.AutomaticUpdates && AutoUpdateText.Notification(summary, localizer) is { } toast && !isWindowVisible())
                show(toast);
        }
        catch (Exception error)
        {
            logger.LogError(error, "The auto-update pass failed");
        }
        finally
        {
            lock (_gate)
                _pass = null;
            pass.Dispose();
            RaiseRunningChanged();
        }
    }

    /// <summary>A throwing handler must not escape: the Listen path discards the pass's task.</summary>
    private void RaiseRunningChanged()
    {
        try
        {
            RunningChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            logger.LogError(error, "A RunningChanged handler failed");
        }
    }

    public void Dispose()
    {
        StopListening();
        Cancel();
    }
}
