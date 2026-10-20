namespace Raven.Core.Updates;

public sealed class SelfUpdateMaintenance(SelfUpdateOptions options, SelfUpdateFiles files)
{
    public Task CleanupAsync(CancellationToken cancellationToken = default) =>
        files.CleanupWorkspacesAsync(options.WorkspaceRoot, cancellationToken);

    public bool HasFailure => File.Exists(options.FailureMarkerPath);

    public void AcknowledgeFailure() => File.Delete(options.FailureMarkerPath);
}
