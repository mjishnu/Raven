using Raven.Core.Packages;
using StoreListings.Library;
using StoreVersion = StoreListings.Library.Version;
using Version = System.Version;

namespace Raven.Tests.Updates;

internal sealed class FakeRegistrationState : IPackageRegistrationState
{
    public HashSet<string> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRegistrationPending(string packageFamilyName) => Pending.Contains(packageFamilyName);
}

internal sealed class FakeVersionLookup : IStoreVersionLookup
{
    public string? Version { get; set; }
    public int Calls { get; private set; }
    public int BatchCalls { get; private set; }
    public List<StoreVersionQuery> LastBatch { get; } = [];
    public List<int> BatchSizes { get; } = [];
    public string? LastArchRid { get; private set; }
    public Action? OnLookup { get; set; }

    public Task<Fe3CatalogClient.Fe3Result<string>> GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string archRid,
        CancellationToken cancellationToken
    )
    {
        Calls++;
        LastArchRid = archRid;
        OnLookup?.Invoke();
        return Task.FromResult(Result());
    }

    public Task<IReadOnlyDictionary<string, Fe3CatalogClient.Fe3Result<string>>> GetLatestPackagedVersionsAsync(
        IReadOnlyList<StoreVersionQuery> apps,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        lock (BatchSizes)
        {
            BatchCalls++;
            BatchSizes.Add(apps.Count);
            LastBatch.Clear();
            LastBatch.AddRange(apps);
        }
        OnLookup?.Invoke();
        return Task.FromResult<IReadOnlyDictionary<string, Fe3CatalogClient.Fe3Result<string>>>(
            apps.ToDictionary(app => app.ProductId, _ => Result()));
    }

    private Fe3CatalogClient.Fe3Result<string> Result() => Version is null
        ? Fe3CatalogClient.Fe3Result<string>.Fail(DownloadUrlFailureReason.StoreQueryFailed)
        : Fe3CatalogClient.Fe3Result<string>.Ok(Version);
}

internal sealed class FixedArchitecture(string archRid) : IArchitectureSelectorService
{
    public string SelectedArchRid => archRid;
    public StoreEdgeFDArch SelectedStoreEdgeArchitecture => StoreEdgeFDArch.X64;
    public Task InitializeAsync() => Task.CompletedTask;
    public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) => Task.CompletedTask;
    public Task ResetToDefaultAsync() => Task.CompletedTask;
}

public class UpdateDetectorTests
{
    [Fact]
    public async Task FailedFe3Lookup_IsCheckFailed_NotUpToDate()
    {
        var check = await CheckAsync(Installed("1.0.0.0"), Catalog("2.0.0.0"));
        Assert.Equal("CheckFailed", check.State.ToString());
        Assert.Null(check.StoreVersion);
        Assert.False(check.HasUpdate);
    }

    [Fact]
    public async Task CancelledLookup_DoesNotReportFailureOrUpToDate()
    {
        using var cts = new CancellationTokenSource();
        _fe3.OnLookup = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateDetector().CheckAsync(
            ProductId, Installed("1.0.0.0"), [Catalog("2.0.0.0")], Market.US, Lang.en, cts.Token));
    }

    private const string ProductId = "9NTEST";
    private const string Pfn = "Contoso.App_8wekyb3d8bbwe";

    private readonly FakeVersionLookup _fe3 = new();
    private readonly FakeRegistrationState _registration = new();

    private UpdateDetector CreateDetector(string preferredArch = "x64") =>
        new(_fe3, new FixedArchitecture(preferredArch), _registration);

    private static InstalledPackage Installed(string version, string? arch = "x64") =>
        new(Pfn, "Contoso", Version.Parse(version), arch);

    internal static DCATPackage Catalog(string version, string arch = "x64", DeviceFamily family = DeviceFamily.Desktop) => new()
    {
        ProductId = ProductId,
        Title = "Contoso",
        Description = string.Empty,
        ShortDescription = string.Empty,
        PublisherName = "Contoso",
        RevisionId = "1",
        PackageFamilyName = Pfn,
        PackageIdentityName = "Contoso.App",
        PackageFullName = $"Contoso.App_{version}_{arch}__8wekyb3d8bbwe",
        IsBundle = false,
        Rating = 0,
        RatingCount = 0,
        Logo = new Image(string.Empty, "Transparent", 0, 0),
        Screenshots = [],
        AppVersion = StoreVersion.Parse(version, null),
        PlatformDependencies = [new() { Platform = family, MinVersion = new StoreVersion(10, 0, 0, 0) }],
    };

    private Task<UpdateCheck> CheckAsync(InstalledPackage? installed, params DCATPackage[] catalog) =>
        CreateDetector().CheckAsync(ProductId, installed, catalog, Market.US, Lang.en, TestContext.Current.CancellationToken);

    [Fact]
    public async Task NotInstalled_NeverAsksFe3()
    {
        var check = await CheckAsync(null, Catalog("2.0.0.0"));

        Assert.Equal(UpdateState.NotInstalled, check.State);
        Assert.Equal("2.0.0.0", check.StoreVersion);
        Assert.Equal(0, _fe3.Calls);
    }

    [Fact]
    public async Task AnInstalledApp_IsJudgedByFe3_EvenWhenTheCatalogLagsBehind()
    {
        _fe3.Version = "1.4.31.0";

        var check = await CheckAsync(Installed("1.4.30.0"), Catalog("1.4.30.0"));

        Assert.Equal((UpdateState.Available, "1.4.31.0"), (check.State, check.StoreVersion));
        Assert.Equal(1, _fe3.Calls);
    }

    [Fact]
    public async Task Fe3NotNewer_IsUpToDate_WhateverTheCatalogSays()
    {
        _fe3.Version = "1.0.0.0";

        var check = await CheckAsync(Installed("1.0.0.0"), Catalog("2.0.0.0"));

        Assert.Equal((UpdateState.UpToDate, "1.0.0.0"), (check.State, check.StoreVersion));
    }

    [Fact]
    public async Task AnFe3VersionThatCantBeCompared_IsCheckFailed()
    {
        _fe3.Version = "4294967295.0.0.0";

        var check = await CheckAsync(Installed("1.0.0.0"), Catalog("1.0.0.0"));

        Assert.Equal(UpdateState.CheckFailed, check.State);
    }

    [Fact]
    public async Task NotInstalled_ShowsTheDesktopCatalogVersion_NotOtherDeviceFamilies()
    {
        var check = await CheckAsync(null, Catalog("1.0.0.0"), Catalog("1.0.70.0", family: DeviceFamily.Xbox));

        Assert.Equal((UpdateState.NotInstalled, "1.0.0.0"), (check.State, check.StoreVersion));
    }

    [Fact]
    public async Task CheckMany_AsksFe3Once_AndDecidesEachApp()
    {
        _fe3.Version = "2.0.0.0";
        var current = new InstalledPackage("Current_pfn", "Current", Version.Parse("2.0.0.0"), "x64");
        var outdated = new InstalledPackage("Outdated_pfn", "Outdated", Version.Parse("1.0.0.0"), "x86");

        var checks = await CreateDetector().CheckManyAsync(
            [new("9NCURRENT", current, [Catalog("2.0.0.0")]), new("9NOUTDATED", outdated, [Catalog("1.0.0.0")])],
            Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal(1, _fe3.BatchCalls);
        Assert.Equal(0, _fe3.Calls);
        Assert.Equal([UpdateState.UpToDate, UpdateState.Available], checks.Select(c => c.State));
        Assert.Equal(["x64", "x86"], _fe3.LastBatch.Select(q => q.ArchRid));
    }

    [Fact]
    public async Task TheInstalledArchitecture_IsCompared_AndAskedFor()
    {
        _fe3.Version = "1.1.0.0";
        var check = await CheckAsync(Installed("1.0.0.0", arch: "x86"), Catalog("1.0.0.0", "x64"), Catalog("1.1.0.0", "x86"));

        Assert.Equal(UpdateState.Available, check.State);
        Assert.Equal("x86", _fe3.LastArchRid);
    }

    [Fact]
    public async Task ANeutralInstalledApp_IsAskedForThisPcsArchitecture()
    {
        _fe3.Version = "2.0.0.0";
        var neutral = new InstalledPackage("Neutral_pfn", "Neutral", Version.Parse("1.0.0.0"), ArchRid: null);

        await CreateDetector().CheckAsync(ProductId, neutral, [Catalog("2.0.0.0")], Market.US, Lang.en, TestContext.Current.CancellationToken);
        await CreateDetector().CheckManyAsync([new(ProductId, neutral, [Catalog("2.0.0.0")])], Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal(SystemInfo.GetSystemArchRid(), _fe3.LastArchRid);
        Assert.Equal(SystemInfo.GetSystemArchRid(), Assert.Single(_fe3.LastBatch).ArchRid);
    }

    [Fact]
    public async Task NotInstalled_ShowsThePreferredArchitecturesCatalogBuild()
    {
        var check = await CreateDetector(preferredArch: "x64").CheckAsync(
            ProductId, null, [Catalog("1.0.0.0", "x64"), Catalog("2.0.0.0", "arm64")],
            Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal("1.0.0.0", check.StoreVersion);
    }

    [Fact]
    public async Task AConfirmedUpdateThatIsAlreadyStaged_IsPendingRestart()
    {
        _fe3.Version = "2.0.0.0";
        _registration.Pending.Add(Pfn);

        var check = await CheckAsync(Installed("1.0.0.0"), Catalog("2.0.0.0"));

        Assert.Equal(UpdateState.PendingRestart, check.State);
        Assert.True(check.HasUpdate);
    }
}
