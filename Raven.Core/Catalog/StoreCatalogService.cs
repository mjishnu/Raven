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
    private readonly DcatPrefetchCache _prefetch;

    internal Func<string, Market, Lang, CancellationToken, Task<Result<IEnumerable<DCATPackage>>>> LoadPackages { get; init; } =
        (id, market, language, ct) => DCATPackage.GetPackagesAsync(id, market, language, true, ct);
    internal Func<string, StoreEdgeFDArch, Market, Lang, CancellationToken, Task<ProductData>> LoadPage { get; init; } = LoadPageAsync;
    internal Func<string, DeviceFamily, Market, Lang, CancellationToken, Task<Result<StoreEdgeFDQuery>>> LoadBundles { get; init; } =
        StoreEdgeFDQuery.GetBundles;

    private static async Task<ProductData> LoadPageAsync(string id, StoreEdgeFDArch arch, Market market, Lang language, CancellationToken ct)
    {
        var result = await StoreEdgeFDPage.GetProductAsync(id, arch, market, language, ct).ConfigureAwait(false);
        if (!result.IsSuccess) throw result.Exception;
        return ProductData.FromStoreEdgeFDPage(result.Value);
    }

    public StoreCatalogService(
        IArchitectureSelectorService architecture,
        IInstalledPackages installed,
        UpdateDetector updates,
        DcatPrefetchCache prefetch)
    {
        _architecture = architecture;
        _installed = installed;
        _updates = updates;
        _prefetch = prefetch;
    }

    public async Task<Product> ProductOrBundleAsync(
        string productId,
        InstallerType installerType,
        CancellationToken cancellationToken = default,
        Market market = Market.US,
        Lang language = Lang.en
    )
    {
        if (installerType == InstallerType.Unknown)
        {
            var resolved = await LoadPage(productId, _architecture.SelectedStoreEdgeArchitecture, market, language, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved.InstallerType != InstallerType.Packaged)
                return new Product(resolved, null);
            installerType = InstallerType.Packaged;
        }

        if (installerType == InstallerType.Packaged)
        {
            var dcatResult = await LoadPackages(
                productId,
                market,
                language,
                cancellationToken
            ).ConfigureAwait(false);

            if (!dcatResult.IsSuccess)
                throw dcatResult.Exception;

            var packages = dcatResult.Value.Where(p => p != null).ToList();

            if (packages.Count == 0)
                throw new StoreCatalogException(StoreCatalogFailure.NoPackages, "No packages found for this product.");

            // Remember this catalog response so an Install/Update click on the page we are
            // about to open can skip re-fetching the identical DCAT data (5-minute TTL).
            _prefetch.Store(productId, market, language, packages);

            // The desktop build for the preferred architecture (Xbox .70 / Core / Mobile builds are
            // ignored, so the shown version is the desktop one).
            var best = UpdateDetector.SelectCatalogPackage(
                packages,
                _architecture.SelectedArchRid,
                SystemInfo.GetExactWindowsVersion()
            );

            if (best == null)
                throw new StoreCatalogException(
                    StoreCatalogFailure.NoSuitablePackage,
                    "Unable to determine a valid package for this product."
                );

            // ---------------------------------------------------------
            // Product Construction
            // ---------------------------------------------------------
            var productData = ProductData.FromDCAT(best);

            if (best.IsBundle)
            {
                var bundlesResult = await LoadBundles(
                    productId,
                    DeviceFamily.Desktop,
                    market,
                    language,
                    cancellationToken
                ).ConfigureAwait(false);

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
                await ConfirmInstalledUpdateVersionAsync(
                    productData,
                    packages,
                    market,
                    language,
                    cancellationToken
                ).ConfigureAwait(false);

                return new Product(productData, null);
            }
        }
        else
        {
            var productData = await LoadPage(
                productId,
                _architecture.SelectedStoreEdgeArchitecture,
                market,
                language,
                cancellationToken
            ).ConfigureAwait(false);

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
        var installed = await _installed.FindAsync(productData.PackageFamilyName, cancellationToken).ConfigureAwait(false);
        if (installed is null)
            return;

        // Show the version the detector compared (the installed architecture's build, verified by FE3
        // when it looked newer), so the page never offers an update the detector didn't confirm.
        var check = await _updates.CheckAsync(productData.ProductId, installed, prefetchedPackages, market, language, cancellationToken).ConfigureAwait(false);
        if (check.State == UpdateState.CheckFailed || check.IsVerified || check.StoreVersion is not null)
            productData.Version = check.StoreVersion;
    }
}
