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
public sealed record PackageDownloadResult(
    PackageDownloadOutcome Outcome,
    string DownloadDirectory,
    string DependenciesDirectory,
    IReadOnlyList<string> CurrentDependencyPaths
);

/// <summary>Downloads a resolved file tree (dependencies first), reusing verified files on disk.</summary>
public interface IPackageDownloader
{
    Task<PackageDownloadResult> DownloadAsync(
        FileEntry entry,
        string productId,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    );
}
