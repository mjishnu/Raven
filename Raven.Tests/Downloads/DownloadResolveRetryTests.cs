using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Updates;
using Raven.Tests.AppAdapters;
using Raven.Tests.Updates;
using StoreListings.Library;
using Version = StoreListings.Library.Version;

namespace Raven.Tests.Downloads;

public sealed class DownloadResolveRetryTests
{
    private const string ProductId = "9NTEST";

    private readonly ProductCache _cache = new();
    private readonly IReadOnlyList<DCATPackage> _catalog;
    private readonly List<string> _linkRequests = [];
    private int _catalogLoads;
    private int _syncs;

    public DownloadResolveRetryTests()
    {
        var package = UpdateDetectorTests.Catalog("2.0.0.0");
        package.WuCategoryId = "category";
        _catalog = [package];
    }

    private Func<string, int, bool> LinkWorks { get; set; } = (_, _) => true;

    private static FE3Handler.SyncUpdatesResponse Builds(string updateId, string arch = "x64") => new()
    {
        Updates =
        [
            new FE3Handler.SyncUpdatesResponse.Update
            {
                UpdateID = updateId,
                RevisionNumber = "1",
                Digest = "digest",
                IsFramework = false,
                FileName = $"Contoso.App_2.0.0.0_{arch}__8wekyb3d8bbwe.msix",
                PackageIdentityName = "Contoso.App",
                Version = Version.Parse("2.0.0.0", null),
                TargetPlatforms = [new() { Family = DeviceFamily.Desktop, MinVersion = Version.Parse("10.0.17763.0", null) }],
            },
        ],
        Bundles = [],
        NewCookie = new FE3Handler.Cookie { CookieData = "cookie", Expiration = "" },
    };

    private DownloadUrlResolver CreateResolver(string selectedArch = "x64")
    {
        var architecture = new FixedArchitecture(selectedArch);
        var fe3 = new Fe3CatalogClient(architecture, new TestLocale(), NullLogger<Fe3CatalogClient>.Instance, TimeProvider.System, _cache)
        {
            LoadCatalog = (_, _, _, _) =>
            {
                _catalogLoads++;
                return Task.FromResult(Result<IEnumerable<DCATPackage>>.Success(_catalog));
            },
            SyncBuilds = (_, _, _) =>
            {
                _syncs++;
                return Task.FromResult(Fe3CatalogClient.Fe3Result<FE3Handler.SyncUpdatesResponse>.Ok(Builds("current")));
            },
        };
        return new DownloadUrlResolver(fe3, architecture, NullLogger<DownloadUrlResolver>.Instance)
        {
            GetDownloadInfo = (update, _, _, _, _) =>
            {
                _linkRequests.Add(update.UpdateID);
                var attempt = _linkRequests.Count(id => id == update.UpdateID);
                return Task.FromResult(LinkWorks(update.UpdateID, attempt)
                    ? Result<PackageDownloadInfo>.Success(new PackageDownloadInfo(new DownloadResource($"https://example.test/{update.UpdateID}", "digest"), null))
                    : Result<PackageDownloadInfo>.Failure(new InvalidOperationException("no download location")));
            },
        };
    }

    private static Task<DownloadUrlResolution> ResolveAsync(DownloadUrlResolver resolver, bool freshStoreData = false) =>
        resolver.ResolveAsync(ProductId, InstallerType.Packaged, Market.US, Lang.en,
            freshStoreData: freshStoreData, cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnX64OnlyApp_FollowsTheSettingForANewInstall_ButThePcForAnUpdate()
    {
        var resolver = CreateResolver(selectedArch: "x86");

        var install = await resolver.ResolveAsync(ProductId, InstallerType.Packaged, Market.US, Lang.en,
            cancellationToken: TestContext.Current.CancellationToken);
        var update = await resolver.ResolveAsync(ProductId, InstallerType.Packaged, Market.US, Lang.en,
            archRid: "x86", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible, install.Failure);
        Assert.Contains("_x64_", update.Entry?.FileName);
    }

    [Fact]
    public async Task AMissingLink_IsAskedForAgain_UntilItArrives()
    {
        LinkWorks = (_, attempt) => attempt == 3;

        var result = await ResolveAsync(CreateResolver());

        Assert.Equal("https://example.test/current", result.Entry?.Url);
        Assert.Equal(3, _linkRequests.Count);
    }

    [Fact]
    public async Task AMissingLink_IsAskedForFiveTimes_ThenTheInstallFails()
    {
        LinkWorks = (_, _) => false;

        var result = await ResolveAsync(CreateResolver());

        Assert.Equal(DownloadUrlFailureReason.DownloadInfoUnavailable, result.Failure);
        Assert.Equal(5, _linkRequests.Count);
    }

    [Fact]
    public async Task CachedBuildsWithoutALink_AreRetriedOnceWithFreshBuilds()
    {
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);
        _cache.SetBuilds(ProductId, Market.US, Lang.en, StoreRing.Retail, Builds("stale"));
        LinkWorks = (id, _) => id == "current";

        var result = await ResolveAsync(CreateResolver());

        Assert.Equal("https://example.test/current", result.Entry?.Url);
        Assert.Equal(1, _syncs);
    }

    [Fact]
    public async Task AnUpdateFromAnUpdateCheck_IgnoresTheCache()
    {
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);
        _cache.SetBuilds(ProductId, Market.US, Lang.en, StoreRing.Retail, Builds("stale"));

        var result = await ResolveAsync(CreateResolver(), freshStoreData: true);

        Assert.Equal("https://example.test/current", result.Entry?.Url);
        Assert.DoesNotContain("stale", _linkRequests);
        Assert.Equal(1, _syncs);
        Assert.Equal(1, _catalogLoads);
    }

    [Fact]
    public async Task AnyFailureFromCachedBuilds_IsRetriedWithFreshBuilds()
    {
        _cache.Open(ProductId, Market.US, Lang.en, _catalog);
        _cache.SetBuilds(ProductId, Market.US, Lang.en, StoreRing.Retail, Builds("stale", arch: "arm64"));

        var result = await ResolveAsync(CreateResolver());

        Assert.Equal("https://example.test/current", result.Entry?.Url);
        Assert.Equal(1, _syncs);
    }
}
