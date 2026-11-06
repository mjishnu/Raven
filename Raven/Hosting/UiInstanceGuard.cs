using System.Security.Principal;

namespace Raven.Hosting;

/// <summary>
/// Keeps one Raven UI per Windows account across sessions and executable copies, so cached settings
/// and download records have one writer. Acquire and dispose on the same thread.
/// </summary>
internal sealed partial class UiInstanceGuard : IDisposable
{
    internal static string MutexName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return GetMutexName(identity.User?.Value
                ?? throw new InvalidOperationException("The current Windows user has no SID."));
        }
    }

    private Mutex? _mutex;

    private UiInstanceGuard(Mutex mutex) => _mutex = mutex;

    public static UiInstanceGuard? TryAcquire() => TryAcquire(MutexName);

    internal static string GetMutexName(string userSid) => @"Global\Raven_SingleInstance_Mutex-" + userSid;

    internal static UiInstanceGuard? TryAcquire(string name)
    {
        // CurrentUserOnly grants the account access even when the first UI is elevated. .NET also
        // uses a Medium integrity label so elevated and unelevated launches share the same guard.
        var mutex = new Mutex(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = !name.StartsWith(@"Global\", StringComparison.Ordinal),
        });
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
