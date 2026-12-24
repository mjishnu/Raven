namespace Raven.Services;

/// <summary>Coordinates final persistence while the UI dispatcher is still running.</summary>
/// <param name="stopPasses">
/// Called once per close, before anything else: no auto-update pass may start, or keep running, while the
/// downloads are saved for the last time.
/// </param>
public sealed class AppShutdownService(Func<Task[]> pendingPreferenceSaves, Func<Task> flushDownloads,
    Action<bool> setInputEnabled, Func<bool>? resetInProgress = null, Action? stopPasses = null)
{
    private Task? _closing;

    public bool IsClosing => _closing is not null;

    // Reset drains its own writes and requests RestartAsync. Waiting for its command here would
    // await that same restart recursively; keep a native close cancelled until reset is done.
    public Task CloseWindowAsync(Action exit) =>
        resetInProgress?.Invoke() == true ? Task.CompletedTask : RunAsync(exit);

    // Called on the UI thread. Publish the task before invoking callbacks: a synchronous native
    // close may raise Closing again, and it must join this operation rather than start another.
    public Task RunAsync(Action exit) => RunAsync(() => { exit(); return true; });

    /// <summary>A declined relaunch returns false and restores the current window.</summary>
    public Task RunAsync(Func<bool> exit)
    {
        if (_closing is not null)
            return _closing;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closing = completion.Task;
        _ = CompleteAsync(exit, completion);
        return completion.Task;
    }

    private async Task CompleteAsync(Func<bool> exit, TaskCompletionSource completion)
    {
        try
        {
            // Runs synchronously, before RunAsync returns. Inside the try, so a throw fails this close
            // instead of leaving it pending forever.
            stopPasses?.Invoke();
            setInputEnabled(false);
            await DrainPreferencesAsync();
            await flushDownloads();
            await DrainPreferencesAsync();
            if (!exit())
            {
                _closing = null;
                setInputEnabled(true);
            }
            completion.SetResult();
        }
        catch (Exception error)
        {
            _closing = null;
            try { setInputEnabled(true); }
            catch (Exception restoreError) { error = new AggregateException(error, restoreError); }
            completion.SetException(error);
        }
    }

    private async Task DrainPreferencesAsync()
    {
        Task[] pending;
        do
        {
            pending = pendingPreferenceSaves();
            await Task.WhenAll(pending);
        }
        while (!pending.SequenceEqual(pendingPreferenceSaves()));
    }
}
