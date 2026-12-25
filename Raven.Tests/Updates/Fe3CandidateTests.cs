using Raven.Core.Downloads;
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
    public void LatestVersion_IgnoresBundlesWithNoRunnableApp()
    {
        var armOnly = Package("Contoso.App", "3.0.0.0");
        armOnly.BundledPackages = ["Contoso.App_3.0.0.0_arm__nzyj5cx40ttqa"];
        var x64Only = Package("Contoso.App", "2.0.0.0");
        x64Only.BundledPackages = ["Contoso.App_2.0.0.0_x64__nzyj5cx40ttqa"];

        Assert.Equal("2.0.0.0", Fe3CatalogClient.LatestVersion([armOnly, x64Only], ["Contoso.App"], "x86", "x64", Os).Value);
        Assert.Equal(DownloadUrlFailureReason.ArchitectureIncompatible,
            Fe3CatalogClient.LatestVersion([armOnly], ["Contoso.App"], "x64", "x64", Os).Failure);
    }

    [Fact]
    public void OptionalPackagesOfTheProduct_AreNotCandidates()
    {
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
        FE3Handler.SyncUpdatesResponse.Update[] updates =
        [
            Package("Contoso.App", "2.0.0.0", arch: "x64"),
            Package("Contoso.App", "3.0.0.0", arch: "arm64"),
            Package("Contoso.App", "1.0.0.0", arch: "x64"),
            Package("Fabrikam.App", "9.0.0.0"),
            Package("Microsoft.VCLibs.140.00", "14.0.0.0", framework: true, arch: "x64"),
        ];

        Assert.Equal("2.0.0.0", Fe3CatalogClient.LatestVersion(updates, ["Contoso.App"], "x64", "x64", Os).Value);
        Assert.Equal("9.0.0.0", Fe3CatalogClient.LatestVersion(updates, ["FABRIKAM.APP"], "x64", "x64", Os).Value);
        Assert.Null(Fe3CatalogClient.LatestVersion(updates, ["Missing.App"], "x64", "x64", Os).Value);
    }

    [Theory]
    [InlineData("x86", "x64", "x64 2.0.0.0,x86 2.0.0.0", "x86 2.0.0.0")]
    [InlineData("x86", "x64", "x64 1.0.0.0,x86 2.0.0.0", "x86 2.0.0.0")]
    [InlineData("x86", "x64", "x64 2.0.0.0,x86 1.0.0.0", "x64 2.0.0.0")]
    [InlineData("x86", "x64", "x64 2.0.0.0", "x64 2.0.0.0")]
    [InlineData("x64", "x86", "x64 2.0.0.0,x86 2.0.0.0", "x64 2.0.0.0")]
    [InlineData("x86", "x86", "x64 2.0.0.0,x86 1.0.0.0", "x86 1.0.0.0")]
    [InlineData("x86", "x86", "x64 2.0.0.0", null)]
    [InlineData("x86", "x64", "arm64 2.0.0.0", null)]
    [InlineData("x64", "x64", "x64 1.0.0.0,x86 2.0.0.0", "x86 2.0.0.0")]
    [InlineData("x64", "x64", "x86 2.0.0.0,neutral 2.0.0.0,x64 2.0.0.0", "x64 2.0.0.0")]
    public void SeparatePackages_TakeTheNewestRunnableVersion_ThenTheRequestedArchitecture(
        string installed, string host, string offered, string? expected)
    {
        var updates = offered.Split(',').Select(build => build.Split(' '))
            .Select(build => Package("Contoso.App", build[1], arch: build[0]));

        var best = Fe3CatalogClient.OrderRunnable(updates, installed, host).FirstOrDefault();

        Assert.Equal(expected is null ? null : $"Contoso.App-{expected.Split(' ')[1]}-{expected.Split(' ')[0]}", best?.UpdateID);
    }

    [Fact]
    public void WithoutAKnownIdentity_NoPackageIsACandidate()
    {
        FE3Handler.SyncUpdatesResponse.Update[] updates = [Package("Contoso.App", "1.0.0.0"), Package("Contoso.Extra", "2.0.0.0")];

        Assert.Empty(Fe3CatalogClient.SelectCandidates(updates, [], DeviceFamily.Desktop, Os));
    }
}
