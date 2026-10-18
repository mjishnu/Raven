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
    private readonly IInstalledPackages _installed;
    private readonly UpdateDetector _updates;
    private readonly TimeProvider _time;

    public StoreCatalogService(
        IArchitectureSelectorService architecture,
        IInstalledPackages installed,
        UpdateDetector updates,
        TimeProvider time)
    {
        _architecture = architecture;
        _installed = installed;
        _updates = updates;
        _time = time;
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
            DcatPrefetchCache.Store(productId, market, language, packages, _time);

            // The desktop build for the preferred architecture (Xbox .70 / Core / Mobile builds are
            // ignored, so the shown version is the desktop one).
            var best = UpdateDetector.SelectCatalogPackage(
                packages,
                _architecture.SelectedArchRid,
                SystemInfo.GetExactWindowsVersion()
            );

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
    /// show the version FE3 confirms, so the product page offers "Update" only for a verified update.
    /// </summary>
    private async Task ConfirmInstalledUpdateVersionAsync(
        ProductData productData,
        IReadOnlyList<DCATPackage> prefetchedPackages,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        var installed = await _installed.FindAsync(productData.PackageFamilyName, cancellationToken);
        if (installed is null)
            return;

        // Show the version the detector compared (the installed architecture's build, verified by FE3
        // when it looked newer), so the page never offers an update the detector didn't confirm.
        var check = await _updates.CheckAsync(productData.ProductId, installed, prefetchedPackages, market, language, cancellationToken);
        if (check.IsVerified || check.StoreVersion is not null)
            productData.Version = check.StoreVersion;
    }
}
