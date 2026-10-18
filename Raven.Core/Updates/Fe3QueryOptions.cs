using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>What an FE3 query is about: where, in which language, for which architecture.</summary>
/// <param name="ArchRid">The architecture to look for; null means the user's preferred one.</param>
/// <param name="CatalogPackages">The catalog (DCAT) response already fetched for the product, so it isn't downloaded again.</param>
public sealed record Fe3QueryOptions(
    Market Market = Market.US,
    Lang Language = Lang.en,
    string? ArchRid = null,
    IEnumerable<DCATPackage>? CatalogPackages = null
);

/// <summary>The device family, flight and branch every FE3 request identifies Raven with.</summary>
internal static class Fe3Defaults
{
    public const DeviceFamily DeviceFamily = StoreListings.Library.DeviceFamily.Desktop;
    public const string FlightRing = "Retail";
    public const string FlightingBranchName = "Retail";
    public const string CurrentBranch = "ge_release";
}
