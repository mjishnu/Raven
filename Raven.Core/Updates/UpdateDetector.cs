using Raven.Core.Downloads;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Updates;

public enum UpdateState
{
    NotInstalled,
    UpToDate,
    CheckFailed,

    /// <summary>FE3 confirmed a newer version.</summary>
    Available,

    /// <summary>FE3 confirmed a newer version, and one is already staged until the app next starts.</summary>
    PendingRestart,
}

/// <param name="Installed">The installed package, when there is one.</param>
/// <param name="StoreVersion">FE3's newest version for an installed app; the catalog's for one that isn't installed.</param>
public sealed record UpdateCheck(UpdateState State, InstalledPackage? Installed, string? StoreVersion)
{
    public bool HasUpdate => State is UpdateState.Available or UpdateState.PendingRestart;
}

/// <summary>One installed app to look up in a batched FE3 query.</summary>
/// <param name="CatalogPackages">Its DCAT packages: they give the FE3 category and the app's own package identity.</param>
/// <param name="ArchRid">The installed architecture; null means the user's preferred one.</param>
public sealed record StoreVersionQuery(string ProductId, IReadOnlyList<DCATPackage> CatalogPackages, string? ArchRid);

/// <summary>An installed app whose update state <see cref="UpdateDetector.CheckManyAsync"/> decides.</summary>
public sealed record InstalledAppQuery(string ProductId, InstalledPackage Installed, IReadOnlyList<DCATPackage> CatalogPackages);

/// <summary>The latest version FE3 offers for packaged products.</summary>
public interface IStoreVersionLookup
{
    /// <param name="archRid">The architecture to look for; null means the user's preferred one.</param>
    Task<Fe3CatalogClient.Fe3Result<string>> GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string? archRid,
        CancellationToken cancellationToken
    );

    /// <summary>Looks many apps up in a few batched FE3 queries.</summary>
    /// <returns>A result for every queried product ID.</returns>
    Task<IReadOnlyDictionary<string, Fe3CatalogClient.Fe3Result<string>>> GetLatestPackagedVersionsAsync(
        IReadOnlyList<StoreVersionQuery> apps,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// The one rule for "is there an update?", used by the Updates page, product pages and the background
/// updater (through <see cref="UpdateChecker"/>). FE3, which serves the downloads, decides every
/// installed app: the catalog (DCAT) can lag behind it, so it is never a pre-filter. A confirmed
/// update that is already staged (registration pending) is reported as
/// <see cref="UpdateState.PendingRestart"/>.
/// </summary>
public sealed class UpdateDetector(
    IStoreVersionLookup fe3,
    IArchitectureSelectorService architecture,
    IPackageRegistrationState registration
)
{
    public async Task<UpdateCheck> CheckAsync(
        string productId,
        InstalledPackage? installed,
        IReadOnlyList<DCATPackage> catalogPackages,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        // Nothing to compare: show the catalog version of the build that fits this device.
        if (installed is null)
        {
            var catalogVersion = SelectCatalogPackage(catalogPackages, architecture.SelectedArchRid, SystemInfo.GetExactWindowsVersion())
                ?.AppVersion?.ToString();
            return new(UpdateState.NotInstalled, null, catalogVersion);
        }

        var result = await fe3
            .GetLatestPackagedVersionAsync(productId, catalogPackages, market, language, installed.ArchRid, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Decide(installed, result);
    }

    /// <summary>Decides many installed apps with batched FE3 queries, in the order given.</summary>
    public async Task<IReadOnlyList<UpdateCheck>> CheckManyAsync(
        IReadOnlyList<InstalledAppQuery> apps,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        var results = await fe3
            .GetLatestPackagedVersionsAsync(
                apps.Select(app => new StoreVersionQuery(app.ProductId, app.CatalogPackages, app.Installed.ArchRid)).ToList(),
                market, language, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return apps.Select(app => Decide(app.Installed,
            results.TryGetValue(app.ProductId, out var result)
                ? result
                : Fe3CatalogClient.Fe3Result<string>.Fail(DownloadUrlFailureReason.StoreQueryFailed))).ToList();
    }

    private UpdateCheck Decide(InstalledPackage installed, Fe3CatalogClient.Fe3Result<string> result)
    {
        // A version System.Version can't hold can't be compared, so it proves nothing either way.
        if (result.Value is not { } storeVersion || !System.Version.TryParse(storeVersion, out _))
            return new(UpdateState.CheckFailed, installed, null);

        if (!VersionComparison.IsStoreNewer(storeVersion, installed.Version))
            return new(UpdateState.UpToDate, installed, storeVersion);

        var state = registration.IsRegistrationPending(installed.PackageFamilyName)
            ? UpdateState.PendingRestart
            : UpdateState.Available;
        return new(state, installed, storeVersion);
    }

    /// <summary>
    /// The catalog package that fits this device: desktop (or universal) builds this Windows version
    /// can run, falling back to all packages when none match, then the best architecture and version.
    /// Xbox and other device families' builds are ignored, so their version numbers don't count.
    /// </summary>
    public static DCATPackage? SelectCatalogPackage(
        IReadOnlyList<DCATPackage> packages,
        string archRid,
        StoreListings.Library.Version osVersion
    )
    {
        // A package without platform-dependency data can't be ruled out.
        var desktopPackages = packages
            .Where(p => p.PlatformDependencies?.Any(pd =>
                (pd.Platform == DeviceFamily.Desktop || pd.Platform == DeviceFamily.Universal)
                && pd.MinVersion <= osVersion) ?? true)
            .ToList();

        return ArchSelection.OrderCandidatesByVersionAndArch(
            desktopPackages.Count > 0 ? desktopPackages : packages,
            p => p.PackageFullName ?? p.PackageIdentityName,
            p => p.AppVersion ?? default,
            archRid,
            isPackaged: true
        ).FirstOrDefault();
    }
}
