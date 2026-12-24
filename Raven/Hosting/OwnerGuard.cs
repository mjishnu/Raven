using System.Security.Principal;

namespace Raven.Hosting;

/// <summary>
/// Keeps one Raven owner process per Windows account across sessions and executable copies, so cached
/// settings, download records and update history have one writer. A mutex belongs to the thread that
/// took it: <see cref="TryAcquire()"/> must be disposed on the same thread, while
/// <see cref="AcquireAsync(TimeSpan)"/> holds it on a dedicated thread and may be disposed from any thread.
/// </summary>
internal sealed partial class OwnerGuard : IDisposable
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

    private readonly Mutex _mutex;
    private readonly ManualResetEventSlim? _releaseRequested;
    private readonly ManualResetEventSlim? _released;
    private int _disposed;

    private OwnerGuard(Mutex mutex, bool holdOnOwnThread)
    {
        _mutex = mutex;
        if (holdOnOwnThread)
        {
            _releaseRequested = new ManualResetEventSlim();
            _released = new ManualResetEventSlim();
        }
    }

    public static OwnerGuard? TryAcquire() => TryAcquire(MutexName);

    public static Task<OwnerGuard?> AcquireAsync(TimeSpan wait) => AcquireAsync(MutexName, wait);

    internal static string GetMutexName(string userSid) => @"Global\Raven_SingleInstance_Mutex-" + userSid;

    internal static OwnerGuard? TryAcquire(string name)
    {
        var mutex = Open(name);
        if (WaitOwned(mutex, TimeSpan.Zero))
            return new OwnerGuard(mutex, holdOnOwnThread: false);
        mutex.Dispose();
        return null;
    }

    internal static Task<OwnerGuard?> AcquireAsync(string name, TimeSpan wait)
    {
        var completion = new TaskCompletionSource<OwnerGuard?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => HoldOnThisThread(name, wait, completion))
        {
            IsBackground = true,
            Name = "Raven owner guard",
        };
        thread.Start();
        return completion.Task;
    }

    private static void HoldOnThisThread(string name, TimeSpan wait, TaskCompletionSource<OwnerGuard?> completion)
    {
        OwnerGuard guard;
        try
        {
            var mutex = Open(name);
            if (!WaitOwned(mutex, wait))
            {
                mutex.Dispose();
                completion.SetResult(null);
                return;
            }
            guard = new OwnerGuard(mutex, holdOnOwnThread: true);
        }
        catch (Exception error)
        {
            completion.SetException(error);
            return;
        }

        completion.SetResult(guard);
        guard._releaseRequested!.Wait();
        guard._mutex.ReleaseMutex();
        guard._mutex.Dispose();
        guard._released!.Set();
    }

    private static Mutex Open(string name) =>
        // CurrentUserOnly grants the account access even when the first owner is elevated. .NET also
        // uses a Medium integrity label so elevated and unelevated launches share the same guard.
        new(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = !name.StartsWith(@"Global\", StringComparison.Ordinal),
        });

    private static bool WaitOwned(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_releaseRequested is null)
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
            return;
        }
        _releaseRequested.Set();
        _released!.Wait();
        _releaseRequested.Dispose();
        _released.Dispose();
    }
}
