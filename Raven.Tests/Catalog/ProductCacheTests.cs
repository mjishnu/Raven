using Raven.Core.Settings;
using Raven.Tests.Updates;
using StoreListings.Library;

namespace Raven.Tests.Catalog;

public class ProductCacheTests
{
    private readonly ProductCache _cache = new();
    private readonly IReadOnlyList<DCATPackage> _catalog = [UpdateDetectorTests.Catalog("1.0.0.0")];

    private static FE3Handler.SyncUpdatesResponse Builds() => new()
    {
        Updates = [],
        Bundles = [],
        NewCookie = new FE3Handler.Cookie { CookieData = "cookie", Expiration = "" },
    };

    [Fact]
    public void Catalog_IsKeptForTheSameProductMarketAndLanguageOnly()
    {
        _cache.Open("9NTEST", Market.US, Lang.en, _catalog);

        Assert.Same(_catalog, _cache.GetCatalog("9ntest", Market.US, Lang.en));
        Assert.Null(_cache.GetCatalog("9NOTHER", Market.US, Lang.en));
        Assert.Null(_cache.GetCatalog("9NTEST", Market.GB, Lang.en));
        Assert.Null(_cache.GetCatalog("9NTEST", Market.US, Lang.fr));
    }

    [Fact]
    public void Builds_AreKeptForTheirRingOnly()
    {
        var builds = Builds();
        _cache.SetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail, builds);

        Assert.Same(builds, _cache.GetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail));
        Assert.Null(_cache.GetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Fast));
    }

    [Fact]
    public void OpeningTheProductAgain_DropsItsBuilds()
    {
        _cache.Open("9NTEST", Market.US, Lang.en, _catalog);
        _cache.SetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail, Builds());

        _cache.Open("9NTEST", Market.US, Lang.en, _catalog);

        Assert.Null(_cache.GetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail));
        Assert.Same(_catalog, _cache.GetCatalog("9NTEST", Market.US, Lang.en));
    }

    [Fact]
    public void AddingTheCatalogLater_KeepsTheBuilds()
    {
        var builds = Builds();
        _cache.SetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail, builds);

        _cache.SetCatalog("9NTEST", Market.US, Lang.en, _catalog);

        Assert.Same(builds, _cache.GetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail));
        Assert.Same(_catalog, _cache.GetCatalog("9NTEST", Market.US, Lang.en));
    }

    [Fact]
    public void AnotherProduct_ReplacesTheWholeEntry()
    {
        _cache.Open("9NTEST", Market.US, Lang.en, _catalog);
        _cache.SetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail, Builds());

        _cache.SetBuilds("9NOTHER", Market.US, Lang.en, StoreRing.Retail, Builds());

        Assert.Null(_cache.GetCatalog("9NTEST", Market.US, Lang.en));
        Assert.Null(_cache.GetBuilds("9NTEST", Market.US, Lang.en, StoreRing.Retail));
        Assert.Null(_cache.GetCatalog("9NOTHER", Market.US, Lang.en));
    }
}
