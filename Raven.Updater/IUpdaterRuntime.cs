namespace Raven.Updater;

internal interface IUpdaterRuntime
{
    IDisposable AcquireInterlock();
    bool WaitForRavenExit(UpdateOptions options, TimeSpan timeout);
    bool IsTargetWritable(string directory);
    int RunElevatedCopy(UpdateOptions options);
    void Relaunch(UpdateOptions options);
}
