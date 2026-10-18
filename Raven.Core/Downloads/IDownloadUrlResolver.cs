using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>The file tree to download (dependencies under <see cref="FileEntry.Dependencies"/>), or why there is none.</summary>
public sealed record DownloadUrlResolution(FileEntry? Entry, DownloadUrlFailureReason? Failure = null)
{
    public static DownloadUrlResolution Fail(DownloadUrlFailureReason failure) => new(null, failure);
}

/// <summary>Resolves the download URLs for a Store product.</summary>
public interface IDownloadUrlResolver
{
    /// <param name="archRid">The architecture to resolve; null means the user's preferred one.</param>
    Task<DownloadUrlResolution> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        CancellationToken cancellationToken = default
    );
}
