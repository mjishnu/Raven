using Raven.Core.Downloads;
using Raven.Core.Installation;
using StoreListings.Library;

namespace Raven.Core.Jobs;

/// <summary>One "get this app onto the machine" job: resolve → download → (optionally) install.</summary>
/// <param name="ArchRid">The architecture to download; null means the user's preferred one. Updates pass
/// the installed package's architecture.</param>
/// <param name="Title">Names the download folder and the product's record when the runner creates it.</param>
/// <param name="PackageFamilyName">Stored on a record the runner creates.</param>
/// <param name="FreshStoreData">Ask the Store afresh instead of reusing the open product page's cached data.</param>
public sealed record PackageJobRequest(
    string ProductId,
    InstallerType InstallerType,
    Market Market,
    Lang Language,
    bool DownloadOnly = false,
    bool IgnoreDependencyFilter = false,
    PackageInstallOptions Install = default,
    string? ArchRid = null,
    string? Title = null,
    string? PackageFamilyName = null,
    PackageVersionTarget? VersionTarget = null,
    bool FreshStoreData = false
);
