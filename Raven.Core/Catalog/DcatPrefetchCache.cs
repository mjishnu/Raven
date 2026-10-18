using StoreListings.Library;

namespace Raven.Core.Catalog;

/// <summary>
/// Single-entry, TTL-gated cache of the last DCAT package list fetched when a product page
/// was opened. Consumed only by the install path (<see cref="Raven.Core.Downloads.DownloadUrlResolver"/>), so clicking
/// Install/Update seconds after opening an AppPage skips re-downloading the exact catalog
/// response that just rendered the page. Deliberately NOT consulted by version checks, which
/// keep fresh-fetch semantics, and never attached to ProductData (which would pin it on the
/// DownloadManagerService singleton). A singleton in DI; it owns its clock.
/// </summary>
public sealed class DcatPrefetchCache(TimeProvider time)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private string? _productId;
    private Market _market;
    private Lang _language;
    private DateTimeOffset _fetchedAt;
    private IReadOnlyList<DCATPackage>? _packages;

    public void Store(string productId, Market market, Lang language, IReadOnlyList<DCATPackage> packages)
    {
        lock (_gate)
        {
            _productId = productId;
            _market = market;
            _language = language;
            _fetchedAt = time.GetUtcNow();
            _packages = packages;
        }
    }

    public IReadOnlyList<DCATPackage>? TryGet(string productId, Market market, Lang language)
    {
        lock (_gate)
        {
            if (_packages is not null
                && string.Equals(_productId, productId, StringComparison.OrdinalIgnoreCase)
                && _market == market
                && _language == language
                && time.GetUtcNow() - _fetchedAt < Ttl)
            {
                return _packages;
            }

            // Expired or mismatched: release the pinned graph now rather than holding the
            // last-viewed product's catalog metadata until the next product page overwrites it.
            _packages = null;
            _productId = null;
            return null;
        }
    }
}
