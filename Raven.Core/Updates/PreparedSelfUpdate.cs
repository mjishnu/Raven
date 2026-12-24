namespace Raven.Core.Updates;

/// <summary>Owns staging until a successfully launched updater takes responsibility for it.</summary>
public sealed partial class PreparedSelfUpdate(string workspaceDirectory, string sourceDirectory, FileStream lease,
    SelfUpdateFiles files, string updaterPath, FileStream runnerLease) : IDisposable
{
    private bool _handedOff;
    public string WorkspaceDirectory { get; } = workspaceDirectory;
    public string SourceDirectory { get; } = sourceDirectory;
    public string UpdaterPath { get; } = updaterPath;

    public void HandOff() => _handedOff = true;

    public void Dispose()
    {
        runnerLease.Dispose();
        lease.Dispose();
        if (!_handedOff)
            files.TryDeleteWorkspace(WorkspaceDirectory);
    }
}
