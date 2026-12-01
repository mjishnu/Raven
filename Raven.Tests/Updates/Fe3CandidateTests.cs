using Raven.Core.Updates;
using StoreListings.Library;
using Version = StoreListings.Library.Version;

namespace Raven.Tests.Updates;

public sealed class Fe3CandidateTests
{
    private static readonly Version Os = Version.Parse("10.0.26100.0", null);

    private static FE3Handler.SyncUpdatesResponse.Update Package(string identity, string version, bool framework = false, string arch = "neutral") => new()
    {
        UpdateID = identity + "-" + version + "-" + arch,
        RevisionNumber = "1",
        Digest = "digest",
        IsFramework = framework,
        FileName = arch == "neutral" ? $"{identity}_{version}_neutral_~_nzyj5cx40ttqa.appxbundle" : $"{identity}_{version}_{arch}__nzyj5cx40ttqa.appx",
        PackageIdentityName = identity,
        Version = Version.Parse(version, null),
        TargetPlatforms = [new() { Family = DeviceFamily.Desktop, MinVersion = Version.Parse("10.0.17763.0", null) }],
    };

    [Fact]
    public void OptionalPackagesOfTheProduct_AreNotCandidates()
    {
        // iTunes: FE3 also returns its two optional packages, which can't install without iTunes.
        FE3Handler.SyncUpdatesResponse.Update[] updates =
        [
            Package("AppleInc.iTunes.MobileDeviceSupport", "1.0.1.0"),
            Package("AppleInc.iTunes", "12139.12003.62022.0"),
            Package("AppleInc.iTunes.iPodVoiceOver", "1.0.1.0"),
            Package("Microsoft.VCLibs.140.00.UWPDesktop", "14.0.33728.0", framework: true),
        ];

        var candidates = Fe3CatalogClient.SelectCandidates(updates, ["AppleInc.iTunes"], DeviceFamily.Desktop, Os);

        Assert.Equal(["AppleInc.iTunes"], candidates.Select(c => c.PackageIdentityName));
    }

    [Fact]
    public void IdentityMatch_IgnoresCase_AndKeepsEveryVersionNewestFirst()
    {
        // DCAT spells some identities in capitals.
        FE3Handler.SyncUpdatesResponse.Update[] updates =
        [
            Package("Microsoft.ZuneMusic", "11.2604.9.0"),
            Package("Microsoft.ZuneMusic", "11.2609.11.0"),
        ];

        var candidates = Fe3CatalogClient.SelectCandidates(updates, ["MICROSOFT.ZUNEMUSIC"], DeviceFamily.Desktop, Os);

        Assert.Equal(["11.2609.11.0", "11.2604.9.0"], candidates.Select(c => c.Version.ToString()));
    }

    [Fact]
    public void LatestVersion_PicksEachAppsOwnNewestBuildForItsArchitecture_FromASharedResponse()
    {
        // One batched sync answers for several apps at once.
        FE3Handler.SyncUpdatesResponse.Update[] updates =
        [
            Package("Contoso.App", "2.0.0.0", arch: "x64"),
            Package("Contoso.App", "3.0.0.0", arch: "arm64"),
            Package("Contoso.App", "1.0.0.0", arch: "x64"),
            Package("Fabrikam.App", "9.0.0.0"),
            Package("Microsoft.VCLibs.140.00", "14.0.0.0", framework: true, arch: "x64"),
        ];

        Assert.Equal("2.0.0.0", Fe3CatalogClient.LatestVersion(updates, ["Contoso.App"], "x64", Os).Value);
        Assert.Equal("9.0.0.0", Fe3CatalogClient.LatestVersion(updates, ["FABRIKAM.APP"], "x64", Os).Value);
        Assert.Null(Fe3CatalogClient.LatestVersion(updates, ["Missing.App"], "x64", Os).Value);
    }

    [Fact]
    public void WithoutAKnownIdentity_EveryAppPackageIsACandidate()
    {
        FE3Handler.SyncUpdatesResponse.Update[] updates = [Package("Contoso.App", "1.0.0.0"), Package("Contoso.Extra", "2.0.0.0")];

        var candidates = Fe3CatalogClient.SelectCandidates(updates, [], DeviceFamily.Desktop, Os);

        Assert.Equal(["Contoso.Extra", "Contoso.App"], candidates.Select(c => c.PackageIdentityName));
    }
}
