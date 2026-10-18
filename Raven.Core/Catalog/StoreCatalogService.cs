using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Core.Updates;
using StoreListings.Library;

namespace Raven.Core.Catalog;

/// <summary>
/// Loads a product's details (and bundle contents) from the Store catalog, choosing the package
/// that matches this device's architecture and Windows version.
/// </summary>
public sealed class StoreCatalogService
{
    private readonly IArchitectureSelectorService _architecture;
    private readonly VersionCheckService _versionCheck;

    public StoreCatalogService(IArchitectureSelectorService architecture, VersionCheckService versionCheck)
    {
        _architecture = architecture;
        _versionCheck = versionCheck;
    }

    public async Task<Product> ProductOrBundleAsync(
        string productId,
        InstallerType installerType,
        CancellationToken cancellationToken = default,
        Market market = Market.US,
        Lang language = Lang.en,
        bool skipVersionCheck = false
    )
    {
        if (installerType == InstallerType.Packaged)
        {
            var dcatResult = await DCATPackage.GetPackagesAsync(
                productId,
                market,
                language,
                includeNeutral: true,
                cancellationToken
            );

            if (!dcatResult.IsSuccess)
                throw dcatResult.Exception;

            var packages = dcatResult.Value.Where(p => p != null).ToList();

            if (packages.Count == 0)
                throw new Exception("No packages found for this product.");

            // Remember this catalog response so an Install/Update click on the page we are
            // about to open can skip re-fetching the identical DCAT data (5-minute TTL).
            DcatPrefetchCache.Store(productId, market, language, packages);

            // ---------------------------------------------------------
            // Architecture Selection
            // ---------------------------------------------------------
            var archRid = _architecture.SelectedArchRid;

            // Ignore other device families' builds (Xbox .70 / Core / Mobile) so the shown version
            // is the desktop one; fall back to everything if the catalog matches none.
            var osVersion = SystemInfo.GetExactWindowsVersion();
            var desktopPackages = packages
                .Where(p => p.PlatformDependencies?.Any(pd =>
                    (pd.Platform == DeviceFamily.Desktop || pd.Platform == DeviceFamily.Universal)
                    && pd.MinVersion <= osVersion) ?? true)
                .ToList();

            var best = ArchSelection.OrderCandidatesByVersionAndArch(
                desktopPackages.Count > 0 ? desktopPackages : packages,
                p => p.PackageFullName ?? p.PackageIdentityName,
                p => p.AppVersion ?? default,
                archRid,
                isPackaged: true
            ).FirstOrDefault();

            if (best == null)
                throw new Exception("Unable to determine a valid package for this product.");

            // ---------------------------------------------------------
            // Product Construction
            // ---------------------------------------------------------
            var productData = ProductData.FromDCAT(best);

            if (best.IsBundle)
            {
                var bundlesResult = await StoreEdgeFDQuery.GetBundles(
                    productId,
                    DeviceFamily.Desktop,
                    market,
                    language,
                    cancellationToken
                );

                if (bundlesResult.IsSuccess)
                {
                    return new Product(productData, bundlesResult.Value);
                }
                else
                {
                    throw bundlesResult.Exception;
                }
            }
            else
            {
                if (!skipVersionCheck)
                {
                    await ConfirmInstalledUpdateVersionAsync(
                        productData,
                        packages,
                        market,
                        language,
                        cancellationToken
                    );
                }

                return new Product(productData, null);
            }
        }
        else
        {
            var pageResult = await StoreEdgeFDPage.GetProductAsync(
                productId,
                _architecture.SelectedStoreEdgeArchitecture,
                market,
                language,
                cancellationToken
            );

            if (!pageResult.IsSuccess)
                throw pageResult.Exception;

            var productData = ProductData.FromStoreEdgeFDPage(pageResult.Value);
            return new Product(productData, null);
        }
    }

    /// <summary>
    /// For an installed packaged app whose catalog (DCAT) version looks newer than what's installed,
    /// confirm the update against FE3 
    /// </summary>
    private async Task ConfirmInstalledUpdateVersionAsync(
        ProductData productData,
        IReadOnlyList<DCATPackage> prefetchedPackages,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        var installedVersion = PackagedAppDiscovery.GetInstalledVersion(productData.PackageFamilyName);

        if (!VersionComparison.IsStoreNewer(productData.Version, installedVersion))
            return;

        var verifiedVersion = await _versionCheck.GetLatestVersionAsync(
            productData.ProductId,
            InstallerType.Packaged,
            cancellationToken,
            prefetchedPackages: prefetchedPackages,
            market: market,
            language: language
        );

        productData.Version = verifiedVersion;
    }
}
