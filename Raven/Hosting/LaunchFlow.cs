namespace Raven.Hosting;

/// <summary>The launch ordering shared by Program and its UI-free regression tests.</summary>
internal static class LaunchFlow
{
    internal const string DuplicateWarning = "Another instance of Raven is already running.\nPlease close it before launching this one.";
    internal const string WarningCaption = "Raven";
    internal const uint WarningFlags = 0x00000030; // MB_OK | MB_ICONWARNING
    internal const int ParentExitTimeoutMilliseconds = 10000;

    public static IDisposable? EnterUi(
        LaunchArgs launch,
        Action backgroundUpdate,
        Action<int> waitForProcess,
        Func<bool> redirect,
        Func<IDisposable?> acquireGuard,
        Action warnDuplicate,
        Func<bool>? maintenanceActive = null)
    {
        if (launch.BackgroundUpdate)
        {
            backgroundUpdate();
            return null;
        }

        if (launch.WaitForPid is { } pid)
            waitForProcess(pid);
        if (maintenanceActive?.Invoke() == true)
            return null;
        if (redirect())
            return null;

        var guard = acquireGuard();
        if (maintenanceActive?.Invoke() == true)
        {
            guard?.Dispose();
            return null;
        }
        if (guard is null)
            warnDuplicate();
        return guard;
    }
}
