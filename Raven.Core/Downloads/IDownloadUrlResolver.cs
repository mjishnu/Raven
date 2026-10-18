using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>Resolves the download URLs for a Store product.</summary>
public interface IDownloadUrlResolver
{
    /// <summary>
    /// Returns the file tree to download (dependencies under <see cref="FileEntry.Dependencies"/>),
    /// or <c>null</c> when it cannot be resolved; <paramref name="onFailure"/> then receives the reason.
    /// </summary>
    /// <param name="archRid">The architecture to resolve; null means the user's preferred one.</param>
    Task<FileEntry?> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        Action<DownloadUrlFailureReason>? onFailure = null,
        CancellationToken cancellationToken = default
    );
}
