using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Raven.Core.Packages;
using StoreListings.Library;

namespace Raven.Tests.Updates;

public sealed class UpdateCheckerTests
{
    [Fact]
    public async Task NoProductsAtAll_CountEveryRequestedFamilyAsUnchecked()
    {
        var (checker, progress, _) = Create(["Alpha_pfn", "Beta_pfn"], []);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.FailedCount);
        Assert.Empty(result.Updates);
        Assert.Equal((2, 2), progress.Values[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStoreLookup_ReportsWhy(bool throws)
    {
        var error = new HttpRequestException("No such host");
        var checker = new UpdateChecker(
            new UpdateDetector(new FakeVersionLookup(), new FixedArchitecture("x64"), new FakeRegistrationState()),
            new Installed(["Alpha_pfn"]), NullLogger<UpdateChecker>.Instance)
        {
            LoadProducts = (_, _, _, _) => throws
                ? throw error
                : Task.FromResult(Result<List<StoreEdgeFDProduct>>.Failure(error)),
        };

        var result = await checker.CheckForUpdatesAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 1), (result.FailedCount, result.TotalCount));
        Assert.Same(error, result.LookupFailure);
    }

    [Fact]
    public async Task UnlistedFamily_IsNotAStoreAppAndNotUnchecked()
    {
        var alpha = Product("Alpha_pfn");
        var (checker, progress, _) = Create(["Alpha_pfn", "Beta_pfn"], [alpha, alpha]);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.FailedCount);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal((2, 2), progress.Values[^1]);
        Assert.All(progress.Values, value => Assert.InRange(value.Completed, 0, value.Total));
    }

    [Fact]
    public async Task UnrequestedProducts_DoNotAddFailuresOrCatalogQueries()
    {
        var (checker, progress, catalogIds) = Create(["Alpha_pfn"], [Product("Alpha_pfn"), Product("Other_pfn")]);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.FailedCount);
        Assert.Equal(["Alpha_pfn"], catalogIds);
        Assert.Equal((1, 1), progress.Values[^1]);
    }

    [Fact]
    public async Task DuplicateProducts_DoNotDuplicateAnAvailableUpdate()
    {
        var alpha = Product("Alpha_pfn");
        var (checker, progress, _) = Create(["Alpha_pfn"], [alpha, alpha], hasUpdate: true);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal("Alpha_pfn", Assert.Single(result.Updates).PackageFamilyName);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal((1, 1), progress.Values[^1]);
    }

    [Fact]
    public async Task FamilyMatching_IsCaseInsensitive()
    {
        var (checker, progress, _) = Create(["Alpha_pfn"], [Product("ALPHA_PFN")]);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.FailedCount);
        Assert.Equal((1, 1), progress.Values[^1]);
    }

    [Fact]
    public async Task EachLookupBatch_IsCheckedWithFe3AsItArrives_AndProgressAdvancesPerBatch()
    {
        var families = Enumerable.Range(0, 12).Select(i => $"App{i}_pfn").ToArray();
        var (checker, progress, _, fe3) = CreateWithLookup(families, [.. families.Select(Product)], hasUpdate: true);

        var result = await checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken);

        Assert.Equal(12, result.Updates.Count);
        Assert.Equal([2, 5, 5], fe3.BatchSizes.Order());
        Assert.Equal(0, fe3.Calls);
        var reached = progress.Values.Select(v => v.Completed).ToList();
        Assert.Equal([2, 5, 5], reached.Zip(reached.Prepend(0), (now, before) => now - before).Order());
        Assert.Equal(12, reached[^1]);
    }

    [Fact]
    public async Task AFailingStage_StopsTheCheck_AndReportsItsOwnError()
    {
        var families = Enumerable.Range(0, 12).Select(i => $"App{i}_pfn").ToArray();
        var (checker, progress, _, fe3) = CreateWithLookup(families, [.. families.Select(Product)], hasUpdate: true);
        fe3.OnLookup = () => throw new InvalidOperationException("FE3 broke");

        var check = checker.CheckForUpdatesAsync(progress, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("FE3 broke", (await Assert.ThrowsAsync<InvalidOperationException>(() => check)).Message);
    }

    private static (UpdateChecker Checker, RecordingProgress Progress, List<string> CatalogIds) Create(
        string[] families, List<StoreEdgeFDProduct> products, bool hasUpdate = false)
    {
        var (checker, progress, catalogIds, _) = CreateWithLookup(families, products, hasUpdate);
        return (checker, progress, catalogIds);
    }

    private static (UpdateChecker Checker, RecordingProgress Progress, List<string> CatalogIds, FakeVersionLookup Fe3) CreateWithLookup(
        string[] families, List<StoreEdgeFDProduct> products, bool hasUpdate)
    {
        var catalogIds = new List<string>();
        var fe3 = new FakeVersionLookup { Version = hasUpdate ? "2.0.0.0" : "1.0.0.0" };
        var detector = new UpdateDetector(fe3, new FixedArchitecture("x64"), new FakeRegistrationState());
        var checker = new UpdateChecker(detector, new Installed(families), NullLogger<UpdateChecker>.Instance)
        {
            LoadProducts = (_, _, _, _) => Task.FromResult(Result<List<StoreEdgeFDProduct>>.Success(products)),
            LoadPackages = (ids, _, _, _) =>
            {
                lock (catalogIds)
                    catalogIds.AddRange(ids);
                return Task.FromResult(Result<IEnumerable<DCATPackage.DCATProduct>>.Success(
                    ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => new DCATPackage.DCATProduct
                    {
                        ProductId = id,
                        Packages = [UpdateDetectorTests.Catalog("1.0.0.0")],
                    }).ToList()));
            },
        };
        return (checker, new RecordingProgress(), catalogIds, fe3);
    }

    private static StoreEdgeFDProduct Product(string family) =>
        (StoreEdgeFDProduct)typeof(StoreEdgeFDProduct).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
            .Invoke([family, family, new Image("", "Transparent", 0, 0), new List<Image>(), "", "", "Contoso", "1",
                0d, 0L, 0L, InstallerType.Packaged, false, family]);

    private sealed class Installed(string[] families) : IInstalledPackages
    {
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledPackage>>([.. families.Select(family =>
                new InstalledPackage(family, family, new System.Version(1, 0, 0, 0), "x64"))]);

        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingProgress : IProgress<(int Completed, int Total)>
    {
        public List<(int Completed, int Total)> Values { get; } = [];
        public void Report((int Completed, int Total) value) => Values.Add(value);
    }
}
