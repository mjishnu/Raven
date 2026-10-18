using Raven.Core.Jobs;

namespace Raven.Core.Downloads;

public enum PackageDownloadOutcome
{
    Completed,
    Cancelled,
    Failed,
}

/// <param name="DownloadDirectory">Folder the main package was downloaded to.</param>
/// <param name="DependenciesDirectory">Folder the dependencies were downloaded to.</param>
/// <param name="CurrentDependencyPaths">The dependencies of this download that exist on disk.</param>
/// <param name="MainPackagePath">The main package (or installer), when the download completed.</param>
/// <param name="Error">Why the download failed.</param>
public sealed record PackageDownloadResult(
    PackageDownloadOutcome Outcome,
    string DownloadDirectory,
    string DependenciesDirectory,
    IReadOnlyList<string> CurrentDependencyPaths,
    string? MainPackagePath = null,
    Exception? Error = null
);

/// <summary>Downloads a resolved file tree (dependencies first), reusing verified files on disk.</summary>
public interface IPackageDownloader
{
    Task<PackageDownloadResult> DownloadAsync(
        FileEntry entry,
        DownloadRecordSnapshot record,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    );
}
