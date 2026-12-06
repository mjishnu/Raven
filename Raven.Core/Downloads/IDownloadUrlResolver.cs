using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>The file tree to download (dependencies under <see cref="FileEntry.Dependencies"/>), or why there is none.</summary>
public sealed record DownloadUrlResolution(FileEntry? Entry, DownloadUrlFailureReason? Failure = null)
{
    public static DownloadUrlResolution Fail(DownloadUrlFailureReason failure) => new(null, failure);
}

/// <summary>Available versions with an automatically chosen compatible build each; the automatic Latest is first.</summary>
public sealed record VersionListResult(IReadOnlyList<PackageVersionTarget> Versions, DownloadUrlFailureReason? Failure = null);

/// <summary>Resolves the download URLs for a Store product.</summary>
public interface IDownloadUrlResolver
{
    /// <param name="archRid">The automatic operation's architecture; null means the user's preferred one.</param>
    Task<VersionListResult> GetVersionsAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        string? archRid = null,
        CancellationToken cancellationToken = default
    );

    /// <param name="archRid">The architecture to resolve; null means the user's preferred one.</param>
    /// <param name="freshStoreData">Ask the Store afresh instead of reusing the open product page's cached data.</param>
    Task<DownloadUrlResolution> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        PackageVersionTarget? versionTarget = null,
        bool freshStoreData = false,
        CancellationToken cancellationToken = default
    );
}
