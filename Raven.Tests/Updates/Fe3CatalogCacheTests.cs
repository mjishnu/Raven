using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Catalog;
using Raven.Core.Updates;
using Raven.Tests.AppAdapters;
using StoreListings.Library;
using Version = StoreListings.Library.Version;

namespace Raven.Tests.Updates;

public sealed class Fe3CatalogCacheTests
{
    private const string ProductId = "9NTEST";

    private readonly ProductCache _cache = new();
    private readonly IReadOnlyList<DCATPackage> _catalog;
    private int _catalogLoads;
    private int _syncs;

    public Fe3CatalogCacheTests()
    {
        var package = UpdateDetectorTests.Catalog("2.0.0.0");
        package.WuCategoryId = "category";
        _catalog = [package];
    }

    private Fe3CatalogClient CreateClient() => new(new FixedArchitecture("x64"), new TestLocale(),
        NullLogger<Fe3CatalogClient>.Instance, TimeProvider.System, _cache)
    {
        LoadCatalog = (_, _, _, _) =>
        {
            _catalogLoads++;
            return Task.FromResult(Result<IEnumerable<DCATPackage>>.Success(_catalog));
        },
        SyncBuilds = (_, _, _) =>
        {
            _syncs++;
            var update = new FE3Handler.SyncUpdatesResponse.Update
            {
                UpdateID = "build",
                RevisionNumber = "1",
                Digest = "digest",
                IsFramework = false,
                FileName = "Contoso.App_2.0.0.0_neutral_~_8wekyb3d8bbwe.msixbundle",
                PackageIdentityName = "Contoso.App",
                Version = Version.Parse("2.0.0.0", null),
                TargetPlatforms = [new() { Family = DeviceFamily.Desktop, MinVersion = Version.Parse("10.0.17763.0", null) }],
            };
            return Task.FromResult(Fe3CatalogClient.Fe3Result<FE3Handler.SyncUpdatesResponse>.Ok(new()
            {
                Updates = [update],
                Bundles = [],
                NewCookie = new FE3Handler.Cookie { CookieData = "cookie", Expiration = "" },
            }));
        },
    };

    [Fact]
    public async Task TheVersionPicker_ReusesTheBuildsAndCatalogThePageCheckFetched()
    {
        var client = CreateClient();
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);

        var version = await client.GetLatestPackagedVersionAsync(ProductId, _catalog, Market.US, Lang.en, "x64", TestContext.Current.CancellationToken);
        var context = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);

        Assert.Equal("2.0.0.0", version.Value);
        Assert.True(context.Value!.IsCached);
        Assert.Equal("2.0.0.0", Assert.Single(context.Value.Candidates).Version.ToString());
        Assert.Equal(1, _syncs);
        Assert.Equal(0, _catalogLoads);
    }

    [Fact]
    public async Task OpeningThePageAgain_FetchesFreshBuilds()
    {
        var client = CreateClient();
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);
        await client.GetLatestPackagedVersionAsync(ProductId, _catalog, Market.US, Lang.en, "x64", TestContext.Current.CancellationToken);

        _cache.Open(ProductId, Market.US, Lang.en, _catalog);
        await client.GetLatestPackagedVersionAsync(ProductId, _catalog, Market.US, Lang.en, "x64", TestContext.Current.CancellationToken);

        Assert.Equal(2, _syncs);
    }

    [Fact]
    public async Task AFreshQuery_IgnoresCachedBuilds_AndReplacesThem()
    {
        var client = CreateClient();
        await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);

        var fresh = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en, Fresh: true), TestContext.Current.CancellationToken);
        var reused = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);

        Assert.False(fresh.Value!.IsCached);
        Assert.True(reused.Value!.IsCached);
        Assert.Equal(2, _syncs);
    }

    [Fact]
    public async Task AMissingCatalog_IsFetchedOnce_AndKeptWithTheBuilds()
    {
        var client = CreateClient();

        await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);
        await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);

        Assert.Equal(1, _catalogLoads);
        Assert.Equal(1, _syncs);
    }

    [Fact]
    public async Task TheCategory_IsTakenFromWhicheverCatalogPackageHasOne()
    {
        var withoutCategory = UpdateDetectorTests.Catalog("1.0.0.0");
        var client = CreateClient();
        _cache.Open(ProductId, Market.US, Lang.en, [withoutCategory, .. _catalog]);

        var context = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);

        Assert.NotNull(context.Value);
        Assert.Equal(1, _syncs);
    }

    [Fact]
    public async Task ABatchedLookup_GoesThroughTheSameSync()
    {
        var client = CreateClient();

        var versions = await client.GetLatestPackagedVersionsAsync(
            [new(ProductId, _catalog, "x64"), new("9NOTHER", _catalog, "x64")], Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal("2.0.0.0", versions[ProductId].Value);
        Assert.Equal("2.0.0.0", versions["9NOTHER"].Value);
        Assert.Equal(1, _syncs);
    }

    [Fact]
    public async Task AFreshQuery_IgnoresTheCachedCatalogToo()
    {
        var client = CreateClient();
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);

        await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en, Fresh: true), TestContext.Current.CancellationToken);

        Assert.Equal(1, _catalogLoads);
    }

    [Fact]
    public async Task AProductWithoutAPackageIdentity_FailsLikeTheBatchedLookup()
    {
        var nameless = UpdateDetectorTests.Catalog("2.0.0.0");
        nameless.WuCategoryId = "category";
        nameless.PackageIdentityName = "";
        var client = CreateClient();
        _cache.Open(ProductId, Market.US, Lang.en, [nameless]);

        var single = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en), TestContext.Current.CancellationToken);
        var batched = await client.GetLatestPackagedVersionsAsync([new(ProductId, [nameless], "x64")], Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal(DownloadUrlFailureReason.StoreQueryFailed, single.Failure);
        Assert.Equal(DownloadUrlFailureReason.StoreQueryFailed, batched[ProductId].Failure);
        Assert.Equal(0, _syncs);
    }

    [Fact]
    public async Task CachedBuilds_AreSortedForTheArchitectureAsked()
    {
        var client = CreateClient();
        await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en, ArchRid: "x64"), TestContext.Current.CancellationToken);

        var arm = await client.GetPackagedSelectionContextAsync(ProductId, new(Market.US, Lang.en, ArchRid: "arm64"), TestContext.Current.CancellationToken);

        Assert.True(arm.Value!.IsCached);
        Assert.Equal("arm64", arm.Value.ArchRid);
        Assert.Equal(FE3OSArch.ARM64, arm.Value.OsArch);
        Assert.Equal(1, _syncs);
    }
}
