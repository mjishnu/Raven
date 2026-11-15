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
/// <param name="StoreVersion">The FE3-verified version when <paramref name="IsVerified"/>; otherwise the catalog's.</param>
/// <param name="IsVerified">FE3 was asked (the catalog looked newer, or an Insider ring is on) and returned a version.</param>
public sealed record UpdateCheck(UpdateState State, InstalledPackage? Installed, string? StoreVersion, bool IsVerified)
{
    public bool HasUpdate => State is UpdateState.Available or UpdateState.PendingRestart;
}

/// <summary>The latest version FE3 offers for a packaged product.</summary>
public interface IStoreVersionLookup
{
    /// <summary>
    /// Queries ask for an Insider ring, whose builds the catalog (DCAT) doesn't list, so a catalog
    /// version that isn't newer can't rule an update out.
    /// </summary>
    bool IsFlighted { get; }

    /// <param name="archRid">The architecture to look for; null means the user's preferred one.</param>
    Task<Fe3CatalogClient.Fe3Result<string>> GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string? archRid,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// The one rule for "is there an update?", used by the Updates page, product pages and the background
/// updater (through <see cref="UpdateChecker"/>). The catalog (DCAT) version of the build that fits
/// this device is a cheap pre-filter; only when it is newer than the installed version is FE3 asked
/// (always, on an Insider ring, where the catalog lags), and only a version FE3 confirms counts. A confirmed update that is already staged (registration
/// pending) is reported as <see cref="UpdateState.PendingRestart"/>.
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
        // Compare like with like: the catalog build for the installed package's architecture.
        var archRid = installed?.ArchRid ?? architecture.SelectedArchRid;
        var catalogVersion = SelectCatalogPackage(catalogPackages, archRid, SystemInfo.GetExactWindowsVersion())
            ?.AppVersion?.ToString();

        if (installed is null)
            return new(UpdateState.NotInstalled, null, catalogVersion, IsVerified: false);

        if (!System.Version.TryParse(catalogVersion, out _))
            return new(UpdateState.CheckFailed, installed, null, IsVerified: false);

        if (!fe3.IsFlighted && !VersionComparison.IsStoreNewer(catalogVersion, installed.Version))
            return new(UpdateState.UpToDate, installed, catalogVersion, IsVerified: false);

        var result = await fe3
            .GetLatestPackagedVersionAsync(productId, catalogPackages, market, language, installed.ArchRid, cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (result.Value is not { } verifiedVersion)
            return new(UpdateState.CheckFailed, installed, null, IsVerified: false);

        if (!VersionComparison.IsStoreNewer(verifiedVersion, installed.Version))
            return new(UpdateState.UpToDate, installed, verifiedVersion, IsVerified: true);

        var state = registration.IsRegistrationPending(installed.PackageFamilyName)
            ? UpdateState.PendingRestart
            : UpdateState.Available;
        return new(state, installed, verifiedVersion, IsVerified: true);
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
