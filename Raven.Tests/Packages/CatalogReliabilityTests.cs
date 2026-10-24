using Microsoft.Extensions.Options;
using Raven.Core.Packages;
using Raven.Tests.Updates;
using Raven.Tests.Jobs;
using StoreListings.Library;

namespace Raven.Tests.Packages;

public class CatalogReliabilityTests
{
    private sealed record Candidate(bool Framework, bool Resource, bool Bundle, System.Version Version);

    private sealed class Installed : IInstalledPackages
    {
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledPackage>>([]);
        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            Task.FromResult<InstalledPackage?>(new(packageFamilyName!, "Contoso", new(1, 0, 0, 0), "x86"));
    }

    [Fact]
    public async Task C11CatalogVersionOutsideComparisonRangeIsAFailedCheck()
    {
        var architecture = new FixedArchitecture("x64");
        var detector = new UpdateDetector(new FakeVersionLookup(), architecture, new FakeRegistrationState());
        var check = await detector.CheckAsync("9NTEST",
            await new Installed().FindAsync("Contoso.App_8wekyb3d8bbwe", TestContext.Current.CancellationToken),
            [UpdateDetectorTests.Catalog("4294967295.0.0.0", "x86")], Market.US, Lang.en, TestContext.Current.CancellationToken);
        Assert.Equal(UpdateState.CheckFailed, check.State);
    }

    [Fact]
    public async Task C6UnknownPackagedProductUsesSameInstalledArchitectureAndVerifiedVersionAsTypedEntry()
    {
        var arch = new FixedArchitecture("x64");
        var lookup = new FakeVersionLookup { Version = "1.0.0.0" };
        var installed = new Installed();
        var cache = new DcatPrefetchCache(TimeProvider.System);
        var service = new StoreCatalogService(arch, installed, new UpdateDetector(lookup, arch, new FakeRegistrationState()), cache)
        {
            LoadPage = (_, _, _, _, _) => Task.FromResult(Page(InstallerType.Packaged)),
            LoadPackages = (_, _, _, _) => Task.FromResult(Result<IEnumerable<DCATPackage>>.Success([
                UpdateDetectorTests.Catalog("3.0.0.0", "x64"), UpdateDetectorTests.Catalog("2.0.0.0", "x86")]))
        };
        var typed = await service.ProductOrBundleAsync("9NTEST", InstallerType.Packaged, TestContext.Current.CancellationToken);
        var unknown = await service.ProductOrBundleAsync("9NTEST", InstallerType.Unknown, TestContext.Current.CancellationToken);
        Assert.Equal(typed.ProductInfo.Version, unknown.ProductInfo.Version);
        Assert.Equal("1.0.0.0", unknown.ProductInfo.Version);
        Assert.Equal("x86", lookup.LastArchRid);
        Assert.Equal(2, lookup.Calls);
    }

    [Fact]
    public async Task C6UnknownPackagedBundleRequestsBundleContents()
    {
        var arch = new FixedArchitecture("x64");
        var bundle = UpdateDetectorTests.Catalog("2.0.0.0");
        bundle.IsBundle = true;
        var sentinel = new IOException("bundle lookup reached");
        var service = new StoreCatalogService(arch, new Installed(), new UpdateDetector(new FakeVersionLookup(), arch, new FakeRegistrationState()), new DcatPrefetchCache(TimeProvider.System))
        {
            LoadPage = (_, _, _, _, _) => Task.FromResult(Page(InstallerType.Packaged)),
            LoadPackages = (_, _, _, _) => Task.FromResult(Result<IEnumerable<DCATPackage>>.Success([bundle])),
            LoadBundles = (_, _, _, _, _) => throw sentinel,
        };
        Assert.Same(sentinel, await Assert.ThrowsAsync<IOException>(() => service.ProductOrBundleAsync("9NTEST", InstallerType.Unknown, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void C14LaunchSelectsHighestMainEvenWhenResourceAndBundleComeFirst()
    {
        Candidate resource = new(false, true, false, new(9, 0));
        Candidate bundle = new(false, false, true, new(8, 0));
        Candidate main = new(false, false, false, new(2, 0));
        Candidate oldMain = new(false, false, false, new(1, 0));
        var selected = MainPackagePolicy.Select([resource, bundle, oldMain, main],
            p => MainPackagePolicy.IsMain(p.Framework, p.Resource, p.Bundle), p => p.Version);
        Assert.Same(main, selected);
        Assert.False(MainPackagePolicy.IsMain(false, false, true));
        Assert.Null(MainPackagePolicy.Select([resource, bundle],
            p => MainPackagePolicy.IsMain(p.Framework, p.Resource, p.Bundle), p => p.Version));
    }

    [Fact]
    public void N7FailedLookupRemainsStoreFailureWhileEmptySuccessMeansUnavailable()
    {
        Assert.Equal(DownloadUrlFailureReason.StoreQueryFailed,
            Fe3CatalogClient.ClassifyUnpackagedLookup(Result<List<string>>.Failure(new IOException("Store unavailable"))));
        Assert.Equal(DownloadUrlFailureReason.NoInstallerAvailable,
            Fe3CatalogClient.ClassifyUnpackagedLookup(Result<List<string>>.Success([])));
        Assert.Null(Fe3CatalogClient.ClassifyUnpackagedLookup(Result<List<string>>.Success(["installer"])));
    }

    [Fact]
    public void N4InvalidFilenameIsNormalizedBeforeCreatingDownloadDirectoryAndTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-filename-" + Guid.NewGuid().ToString("N"));
        try
        {
            var records = new MemoryRecordStore();
            records.Add("9NTEST", "Contoso", InstallerType.Unpackaged, null);
            var planner = new DownloadPlanner(records, Options.Create(new PackageDownloaderOptions { DownloadsRoot = root }));
            var plan = planner.Plan(new FileEntry("Contoso: App?.exe", "https://example.test/setup", []), records.Snapshot("9NTEST"));
            Directory.CreateDirectory(plan.DownloadDirectory);
            File.WriteAllText(plan.MainPackagePath, "fixture");
            Assert.Equal("Contoso_ App_.exe", Path.GetFileName(plan.MainPackagePath));
            Assert.Equal("Contoso_ App_", Path.GetFileName(plan.DownloadDirectory));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static ProductData Page(InstallerType type) => new()
    {
        ProductId = "9NTEST", Title = "Contoso", Description = "", PublisherName = "Contoso",
        Logo = new Image("", "Transparent", 0, 0), Screenshots = [], Rating = 0, RatingCount = 0,
        InstallerType = type, PackageFamilyName = "Contoso.App_8wekyb3d8bbwe", Version = "99.0.0.0",
    };
}
