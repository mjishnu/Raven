using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>What an FE3 query is about: where, in which language, for which architecture.</summary>
/// <param name="ArchRid">The architecture to look for; null means the user's preferred one.</param>
/// <param name="CatalogPackages">The catalog (DCAT) response already fetched for the product, so it isn't downloaded again.</param>
/// <param name="Fresh">Ask DCAT and FE3 even when the product is cached.</param>
public sealed record Fe3QueryOptions(
    Market Market = Market.US,
    Lang Language = Lang.en,
    string? ArchRid = null,
    IEnumerable<DCATPackage>? CatalogPackages = null,
    bool Fresh = false
);

/// <summary>The device family, branch and flight FE3 requests identify Raven with.</summary>
internal static class Fe3Defaults
{
    public const DeviceFamily DeviceFamily = StoreListings.Library.DeviceFamily.Desktop;
    public const string CurrentBranch = "ge_release";

    /// <summary>
    /// The FlightRing and FlightingBranchName device attributes for a ring. The update service
    /// ignores the legacy WIF/WIS/RP ring names; Insider builds are offered to the External ring,
    /// per channel branch.
    /// </summary>
    public static (string FlightRing, string FlightingBranchName) GetFlight(StoreRing ring) =>
        ring switch
        {
            StoreRing.ReleasePreview => ("External", "ReleasePreview"),
            StoreRing.Slow => ("External", "Beta"),
            StoreRing.Fast => ("External", "Dev"),
            _ => ("Retail", "Retail"),
        };
}
