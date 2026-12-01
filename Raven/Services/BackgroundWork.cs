using Raven.Contracts.Services;

namespace Raven.Services;

/// <summary>
/// Whether the owner still has work that closing the window would end: claimed download or install
/// jobs, or an auto-update pass. Lets a hidden window close the process once the work is done.
/// </summary>
public sealed class BackgroundWork
{
    internal static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(30);

    private readonly DownloadManagerService _downloads;
    private readonly AutoUpdatePassHost _passes;
    private readonly IUiDispatcher _dispatcher;
    // Set on any thread when a change finds work running; cleared on the UI thread when it finds none.
    private int _busySeen;

    public BackgroundWork(DownloadManagerService downloads, AutoUpdatePassHost passes, IUiDispatcher dispatcher)
    {
        _downloads = downloads;
        _passes = passes;
        _dispatcher = dispatcher;
        downloads.ActiveJobsChanged += OnChanged;
        passes.RunningChanged += OnChanged;
        // Work that began before this existed must still raise BecameIdle when it ends. Seeded after
        // subscribing, with one check queued, so work ending in between raises it too.
        if (IsBusy)
        {
            Volatile.Write(ref _busySeen, 1);
            dispatcher.RunOnUIThread(RaiseIfIdle);
        }
    }

    public bool IsBusy => _downloads.ActiveJobCount > 0 || _passes.IsRunning;

    /// <summary>Raised on the UI thread, once, when the work that was running has all ended.</summary>
    public event EventHandler? BecameIdle;

    /// <summary>
    /// Stops new passes for good, cancels the pass and every claimed job, then waits until they end or
    /// <see cref="CancelWait"/> passes. Every caller exits or restarts afterwards.
    /// </summary>
    public Task CancelAllAsync() => CancelAllAsync(CancelWait);

    internal async Task CancelAllAsync(TimeSpan wait)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs args)
        {
            if (!IsBusy)
                idle.TrySetResult();
        }

        _downloads.ActiveJobsChanged += Check;
        _passes.RunningChanged += Check;
        try
        {
            // No signal may start a pass from here on; then the pass, so it starts no job after the claims are cancelled.
            _passes.StopListening();
            _passes.Cancel();
            _downloads.CancelAll();
            Check(null, EventArgs.Empty);
            await idle.Task.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A job that ignores cancellation must not keep the app from exiting.
        }
        finally
        {
            _downloads.ActiveJobsChanged -= Check;
            _passes.RunningChanged -= Check;
        }
    }

    private void OnChanged(object? sender, EventArgs args)
    {
        if (IsBusy)
            Volatile.Write(ref _busySeen, 1);
        _dispatcher.RunOnUIThread(RaiseIfIdle);
    }

    // Decided on the UI thread, so a burst of changes from several threads raises BecameIdle once.
    private void RaiseIfIdle()
    {
        if (Interlocked.Exchange(ref _busySeen, 0) == 0)
            return;
        if (IsBusy)
        {
            // New work started meanwhile; its end raises the event.
            Volatile.Write(ref _busySeen, 1);
            return;
        }
        BecameIdle?.Invoke(this, EventArgs.Empty);
    }
}
