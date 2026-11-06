namespace Raven.Core.Updates;

public sealed class SelfUpdateMaintenance(SelfUpdateOptions options, SelfUpdateFiles files)
{
    public async Task CleanupAsync(CancellationToken cancellationToken = default)
    {
        await files.CleanupWorkspacesAsync(options.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        await files.CleanupWorkspacesAsync(Path.Combine(options.ApplicationDirectory, SelfUpdateFiles.TransactionsFolder), cancellationToken).ConfigureAwait(false);
    }

    public bool HasFailure => File.Exists(options.FailureMarkerPath) || HasRetainedRecovery();

    private bool HasRetainedRecovery()
    {
        var root = Path.Combine(options.ApplicationDirectory, SelfUpdateFiles.TransactionsFolder);
        return Directory.Exists(root) && Directory.GetDirectories(root).Any(directory =>
            Guid.TryParseExact(Path.GetFileName(directory), "N", out _) && File.Exists(Path.Combine(directory, "recovery-required")));
    }

    public void AcknowledgeFailure() => File.Delete(options.FailureMarkerPath);
}
