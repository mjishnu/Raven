using Raven.Core.Jobs;

namespace Raven.Core.AutoUpdate;

/// <summary>
/// Runs an auto-update pass's package jobs through the owner's shared download pipeline, so they
/// count against the same job limit as manual ones and show in Downloads.
/// </summary>
public interface IAutoUpdateJobs
{
    Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the product's downloaded files and its Downloads row. Must not throw: a failure to
    /// delete is the implementation's to log, and the pass goes on.
    /// </summary>
    void Discard(string productId);
}

/// <summary>How one app's job came out for the pass that asked for it.</summary>
/// <param name="Job">What the job did; null when another job owns the product or the user cancelled it.</param>
/// <param name="CancelledByUser">
/// The user cancelled the app's job from Downloads: the pass counts it cancelled and doesn't try it
/// again, not even after a handover. The next pass checks it afresh.
/// </param>
public sealed record AutoUpdateJobResult(PackageJobResult? Job, bool CancelledByUser = false)
{
    /// <summary>Another job, a manual one say, owns the product; the pass leaves that app alone.</summary>
    public static AutoUpdateJobResult ClaimedElsewhere { get; } = new((PackageJobResult?)null);

    public static AutoUpdateJobResult UserCancelled { get; } = new(null, CancelledByUser: true);
}
