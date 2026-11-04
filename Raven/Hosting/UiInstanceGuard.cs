namespace Raven.Hosting;

/// <summary>
/// Keeps one Raven UI per session across executable copies. Acquire and dispose on the same thread.
/// </summary>
internal sealed partial class UiInstanceGuard : IDisposable
{
    private Mutex? _mutex;

    private UiInstanceGuard(Mutex mutex) => _mutex = mutex;

    public static UiInstanceGuard? TryAcquire() => TryAcquire("Raven_SingleInstance_Mutex");

    internal static UiInstanceGuard? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: false, name);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            return acquired ? new UiInstanceGuard(mutex) : null;
        }
        finally
        {
            if (!acquired)
                mutex.Dispose();
        }
    }

    public void Dispose()
    {
        if (_mutex is not { } mutex)
            return;
        mutex.ReleaseMutex();
        _mutex = null;
        mutex.Dispose();
    }
}
