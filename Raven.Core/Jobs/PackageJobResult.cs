using Raven.Core.Downloads;

namespace Raven.Core.Jobs;

public enum PackageJobOutcome
{
    Completed,
    Cancelled,
    Failed,
}

public enum PackageJobStage
{
    Resolve,
    Download,
    Install,
}

/// <param name="Stage">The stage the job ended in.</param>
/// <param name="ResolveFailure">Why the download URL could not be resolved, when known.</param>
/// <param name="Error">The failure's exception, if any. Install failures have already been written
/// to the record store; resolve failures and <paramref name="Unexpected"/> ones have not.</param>
/// <param name="Unexpected">True when an exception escaped a stage's own error handling.</param>
public sealed record PackageJobResult(
    PackageJobOutcome Outcome,
    PackageJobStage Stage,
    DownloadUrlFailureReason? ResolveFailure = null,
    Exception? Error = null,
    bool Unexpected = false
)
{
    public bool Succeeded => Outcome == PackageJobOutcome.Completed;
}
