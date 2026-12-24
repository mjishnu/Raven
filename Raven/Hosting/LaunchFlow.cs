namespace Raven.Hosting;

/// <summary>How a launch continues: leave, run the UI as the owner, or run the UI and wait for the headless owner to hand over.</summary>
internal enum UiEntry
{
    Exit,
    Owner,
    AwaitHandover,
}

/// <summary>The launch ordering shared by Program and its UI-free regression tests.</summary>
internal static class LaunchFlow
{
    internal const string DuplicateWarning = "Another instance of Raven is already running.\nPlease close it before launching this one.";
    internal const string WarningCaption = "Raven";
    internal const uint WarningFlags = 0x00000030; // MB_OK | MB_ICONWARNING
    internal const int ParentExitTimeoutMilliseconds = 10000;

    public static (UiEntry Entry, IDisposable? Guard) EnterUi(
        LaunchArgs launch,
        Action<IDisposable> backgroundOwner,
        Action<int> waitForProcess,
        Func<bool> redirect,
        Func<IDisposable?> acquireGuard,
        Action warnDuplicate,
        Action requestPass,
        Action requestHandover,
        Func<bool> backgroundOwnerRunning,
        Func<bool>? maintenanceActive = null)
    {
        if (launch.BackgroundUpdate)
        {
            if (maintenanceActive?.Invoke() == true)
                return (UiEntry.Exit, null);
            var owner = acquireGuard();
            if (owner is not null)
                backgroundOwner(owner);
            // A headless owner is already running a pass; a signal nobody reads would linger for the next owner.
            else if (!backgroundOwnerRunning())
                requestPass();
            return (UiEntry.Exit, null);
        }

        if (launch.WaitForPid is { } pid)
            waitForProcess(pid);
        if (maintenanceActive?.Invoke() == true)
            return (UiEntry.Exit, null);
        if (redirect())
            return (UiEntry.Exit, null);

        var guard = acquireGuard();
        if (maintenanceActive?.Invoke() == true)
        {
            guard?.Dispose();
            return (UiEntry.Exit, null);
        }
        if (guard is not null)
            return (UiEntry.Owner, guard);

        if (backgroundOwnerRunning())
        {
            requestHandover();
            return (UiEntry.AwaitHandover, null);
        }

        warnDuplicate();
        return (UiEntry.Exit, null);
    }
}
