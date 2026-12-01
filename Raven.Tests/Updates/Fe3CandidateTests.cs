using Raven.Core.Updates;
using StoreListings.Library;
using Version = StoreListings.Library.Version;

namespace Raven.Tests.Updates;

public sealed class Fe3CandidateTests
{
    private static readonly Version Os = Version.Parse("10.0.26100.0", null);

    private static FE3Handler.SyncUpdatesResponse.Update Package(string identity, string version, bool framework = false) => new()
    {
        UpdateID = identity + "-" + version,
        RevisionNumber = "1",
        Digest = "digest",
        IsFramework = framework,
        FileName = $"{identity}_{version}_neutral_~_nzyj5cx40ttqa.appxbundle",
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
    public void WithoutAKnownIdentity_EveryAppPackageIsACandidate()
    {
        FE3Handler.SyncUpdatesResponse.Update[] updates = [Package("Contoso.App", "1.0.0.0"), Package("Contoso.Extra", "2.0.0.0")];

        var candidates = Fe3CatalogClient.SelectCandidates(updates, [], DeviceFamily.Desktop, Os);

        Assert.Equal(["Contoso.Extra", "Contoso.App"], candidates.Select(c => c.PackageIdentityName));
    }
}
