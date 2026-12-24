namespace Raven.Updater;

internal interface IUpdaterRuntime
{
    bool IsPrivileged { get; }
    void ValidateTarget(UpdateOptions options);
    IDisposable AcquireInterlock();
    IDisposable OpenMaintenanceSignal();
    IUpdatePayload OpenPayload(UpdateOptions options);
    bool WaitForRavenExit(UpdateOptions options, TimeSpan timeout);
    bool IsTargetWritable(string directory);
    int RunElevatedCopy(UpdateOptions options);
    void Relaunch(UpdateOptions options);
}
