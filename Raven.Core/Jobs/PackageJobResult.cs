using Raven.Core.Downloads;
using Raven.Core.Installation;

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
/// <param name="Error">The failure's exception, if any: why the download or install failed, the missing
/// main package, or an <paramref name="Unexpected"/> fault.</param>
/// <param name="Unexpected">True when an exception escaped a stage's own error handling.</param>
/// <param name="InstallOutcome">For a completed install: registered now, or staged until the app next starts.</param>
public sealed record PackageJobResult(
    PackageJobOutcome Outcome,
    PackageJobStage Stage,
    DownloadUrlFailureReason? ResolveFailure = null,
    Exception? Error = null,
    bool Unexpected = false,
    InstallOutcome? InstallOutcome = null
)
{
    public bool Succeeded => Outcome == PackageJobOutcome.Completed;

    /// <summary>The install finished, but the new version registers only when the app next starts.</summary>
    public bool IsRegistrationDeferred => InstallOutcome == Installation.InstallOutcome.RegistrationDeferred;
}
