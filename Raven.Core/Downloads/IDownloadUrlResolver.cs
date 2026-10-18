using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>Resolves the download URLs for a Store product.</summary>
public interface IDownloadUrlResolver
{
    /// <summary>
    /// Returns the file tree to download (dependencies under <see cref="FileEntry.Dependencies"/>),
    /// or <c>null</c> when it cannot be resolved; <paramref name="onFailure"/> then receives the reason.
    /// </summary>
    Task<FileEntry?> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        Action<DownloadUrlFailureReason>? onFailure = null,
        CancellationToken cancellationToken = default
    );
}
