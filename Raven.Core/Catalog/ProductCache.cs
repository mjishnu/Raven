using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Catalog;

/// <summary>
/// The last product's catalog (DCAT) packages and FE3 builds, so the version picker and an install
/// reuse what opening its page fetched. One product at a time; a singleton in DI. Download links
/// are never kept here: an install always asks FE3 for them.
/// </summary>
public sealed class ProductCache
{
    private readonly Lock _gate = new();
    private (string ProductId, Market Market, Lang Language)? _key;
    private IReadOnlyList<DCATPackage>? _catalog;
    private (StoreRing Ring, FE3Handler.SyncUpdatesResponse Builds)? _builds;

    /// <summary>Starts the product's entry over, as opening its page does, so its builds are fetched afresh.</summary>
    public void Open(string productId, Market market, Lang language, IReadOnlyList<DCATPackage> catalog)
    {
        lock (_gate)
        {
            _key = (productId, market, language);
            _catalog = catalog;
            _builds = null;
        }
    }

    public IReadOnlyList<DCATPackage>? GetCatalog(string productId, Market market, Lang language)
    {
        lock (_gate)
            return Matches(productId, market, language) ? _catalog : null;
    }

    public void SetCatalog(string productId, Market market, Lang language, IReadOnlyList<DCATPackage> catalog)
    {
        lock (_gate)
        {
            Select(productId, market, language);
            _catalog = catalog;
        }
    }

    public FE3Handler.SyncUpdatesResponse? GetBuilds(string productId, Market market, Lang language, StoreRing ring)
    {
        lock (_gate)
            return Matches(productId, market, language) && _builds is { } builds && builds.Ring == ring ? builds.Builds : null;
    }

    public void SetBuilds(string productId, Market market, Lang language, StoreRing ring, FE3Handler.SyncUpdatesResponse builds)
    {
        lock (_gate)
        {
            Select(productId, market, language);
            _builds = (ring, builds);
        }
    }

    private bool Matches(string productId, Market market, Lang language) =>
        _key is { } key
        && string.Equals(key.ProductId, productId, StringComparison.OrdinalIgnoreCase)
        && key.Market == market
        && key.Language == language;

    private void Select(string productId, Market market, Lang language)
    {
        if (Matches(productId, market, language))
            return;
        _key = (productId, market, language);
        _catalog = null;
        _builds = null;
    }
}
