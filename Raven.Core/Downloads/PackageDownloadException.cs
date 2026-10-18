namespace Raven.Core.Downloads;

public enum PackageDownloadFailure
{
    /// <summary>No bytes arrived for the stall timeout.</summary>
    Stalled,

    /// <summary>The downloaded main package could not be found on disk.</summary>
    MissingPackage,
}

/// <summary>
/// A download failure with a typed reason. The message is plain English; the app replaces it with
/// localized text before showing or persisting it.
/// </summary>
public sealed class PackageDownloadException(PackageDownloadFailure failure, string message) : Exception(message)
{
    public PackageDownloadFailure Failure { get; } = failure;
}
