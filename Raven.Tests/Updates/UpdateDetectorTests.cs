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
    public bool IsFlighted { get; set; }
    public int Calls { get; private set; }
    public string? LastArchRid { get; private set; }
    public Action? OnLookup { get; set; }

    public Task<Fe3CatalogClient.Fe3Result<string>> GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string? archRid,
        CancellationToken cancellationToken
    )
    {
        Calls++;
        LastArchRid = archRid;
        OnLookup?.Invoke();
        return Task.FromResult(Version is null
            ? Fe3CatalogClient.Fe3Result<string>.Fail(DownloadUrlFailureReason.StoreQueryFailed)
            : Fe3CatalogClient.Fe3Result<string>.Ok(Version));
    }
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
    public async Task ACatalogVersionThatIsNotNewer_IsUpToDate_WithoutAskingFe3()
    {
        var check = await CheckAsync(Installed("2.0.0.0"), Catalog("2.0.0.0"));

        Assert.Equal(UpdateState.UpToDate, check.State);
        Assert.False(check.IsVerified);
        Assert.Equal(0, _fe3.Calls);
    }

    [Fact]
    public async Task ANewerCatalogVersion_IsAnUpdateOnlyWhenFe3ConfirmsIt()
    {
        _fe3.Version = "2.0.0.0";
        var confirmed = await CheckAsync(Installed("1.0.0.0"), Catalog("2.0.0.0"));

        _fe3.Version = "1.0.0.0";
        var refuted = await CheckAsync(Installed("1.0.0.0"), Catalog("2.0.0.0"));

        Assert.Equal((UpdateState.Available, "2.0.0.0", true), (confirmed.State, confirmed.StoreVersion, confirmed.IsVerified));
        Assert.Equal((UpdateState.UpToDate, "1.0.0.0", true), (refuted.State, refuted.StoreVersion, refuted.IsVerified));
    }

    // The catalog only knows retail builds, so on an Insider ring it can't rule an update out.
    [Fact]
    public async Task OnAnInsiderRing_FlightBuildsNewerThanTheCatalogAreFound()
    {
        _fe3.IsFlighted = true;
        _fe3.Version = "1.2.0.0";

        var check = await CheckAsync(Installed("1.1.0.0"), Catalog("1.1.0.0"));

        Assert.Equal((UpdateState.Available, "1.2.0.0", true), (check.State, check.StoreVersion, check.IsVerified));
        Assert.Equal(1, _fe3.Calls);
    }

    // UpdateChecker took the highest AppVersion of every package, Xbox builds included.
    [Fact]
    public async Task OtherDeviceFamiliesBuilds_DontCount()
    {
        var check = await CheckAsync(Installed("1.0.0.0"), Catalog("1.0.0.0"), Catalog("1.0.70.0", family: DeviceFamily.Xbox));

        Assert.Equal(UpdateState.UpToDate, check.State);
        Assert.Equal(0, _fe3.Calls);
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
    public async Task ANeutralInstall_ComparesThePreferredArchitecturesBuild()
    {
        var check = await CreateDetector(preferredArch: "x64").CheckAsync(
            ProductId, Installed("1.0.0.0", arch: null), [Catalog("1.0.0.0", "x64"), Catalog("2.0.0.0", "arm64")],
            Market.US, Lang.en, TestContext.Current.CancellationToken);

        Assert.Equal(UpdateState.UpToDate, check.State);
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
