using System.Security.Principal;

namespace Raven.Hosting;

/// <summary>
/// Cross-process signals between Raven processes of one account: a scheduled launch asks the running
/// owner to run an update pass, and a UI launch asks a headless owner to hand over. Also exposes a marker
/// that tells whether the running owner is the headless one.
/// </summary>
internal sealed partial class OwnerSignals : IDisposable
{
    private readonly string _userSid;
    private readonly EventWaitHandle _passRequested;
    private readonly EventWaitHandle _handoverRequested;

    internal OwnerSignals(string userSid)
    {
        _userSid = userSid;
        _passRequested = OpenEvent(Name("RunPass", userSid));
        _handoverRequested = OpenEvent(Name("Handover", userSid));
    }

    public static OwnerSignals ForCurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new OwnerSignals(identity.User?.Value
            ?? throw new InvalidOperationException("The current Windows user has no SID."));
    }

    public WaitHandle PassRequested => _passRequested;

    public WaitHandle HandoverRequested => _handoverRequested;

    public void RequestPass() => _passRequested.Set();

    public void RequestHandover() => _handoverRequested.Set();

    /// <summary>Marks this process as the headless owner until the result is disposed.</summary>
    public IDisposable HoldBackgroundMarker() => new BackgroundMarker(MarkerName(_userSid));

    public bool IsBackgroundOwnerRunning()
    {
        if (!Mutex.TryOpenExisting(MarkerName(_userSid), Options, out var marker))
            return false;
        marker.Dispose();
        return true;
    }

    internal static string Name(string kind, string userSid) => $@"Global\Raven_{kind}-{userSid}";

    private static string MarkerName(string userSid) => Name("BackgroundOwner", userSid);

    private static NamedWaitHandleOptions Options => new()
    {
        CurrentUserOnly = true,
        CurrentSessionOnly = false,
    };

    private static EventWaitHandle OpenEvent(string name) =>
        new(initialState: false, EventResetMode.AutoReset, name, Options);

    public void Dispose()
    {
        _passRequested.Dispose();
        _handoverRequested.Dispose();
    }

    /// <summary>Holds the marker mutex on a dedicated thread, since a mutex belongs to the thread that took it.</summary>
    private sealed partial class BackgroundMarker : IDisposable
    {
        private readonly ManualResetEventSlim _releaseRequested = new();
        private readonly Thread _thread;
        private Exception? _failure;

        public BackgroundMarker(string name)
        {
            using var held = new ManualResetEventSlim();
            _thread = new Thread(() => Run(name, held)) { IsBackground = true, Name = "Raven background marker" };
            _thread.Start();
            held.Wait();
            if (_failure is { } failure)
                throw new InvalidOperationException("The background owner marker could not be taken.", failure);
        }

        private void Run(string name, ManualResetEventSlim held)
        {
            try
            {
                using var mutex = new Mutex(initiallyOwned: false, name, Options);
                try
                {
                    mutex.WaitOne();
                }
                catch (AbandonedMutexException)
                {
                }
                held.Set();
                _releaseRequested.Wait();
                mutex.ReleaseMutex();
            }
            catch (Exception error)
            {
                _failure = error;
                held.Set();
            }
        }

        public void Dispose()
        {
            _releaseRequested.Set();
            _thread.Join();
            _releaseRequested.Dispose();
        }
    }
}
