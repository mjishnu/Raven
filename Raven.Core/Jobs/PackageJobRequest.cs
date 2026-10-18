using Raven.Core.Installation;
using StoreListings.Library;

namespace Raven.Core.Jobs;

/// <summary>One "get this app onto the machine" job: resolve → download → (optionally) install.</summary>
public sealed record PackageJobRequest(
    string ProductId,
    InstallerType InstallerType,
    Market Market,
    Lang Language,
    bool DownloadOnly = false,
    bool IgnoreDependencyFilter = false,
    PackageInstallOptions Install = default
);
