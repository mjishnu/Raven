using Raven.Core.Packages;
using Windows.System;

namespace Raven.Tests.Packages;

public class InstalledPackagesTests
{
    private static InstalledPackage Package(string pfn, string version, string? arch = "x64") =>
        new(pfn, "Contoso", Version.Parse(version), arch);

    [Fact]
    public async Task GlobalQueryFailure_PropagatesFromProductionAdapter()
    {
        var error = new InvalidOperationException("Package query failed");
        var installed = new InstalledPackages(() => throw error);

        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(
            () => installed.GetStoreAppsAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task EnumerationFailure_PropagatesFromProductionAdapter()
    {
        static IEnumerable<Windows.ApplicationModel.Package> Packages()
        {
            yield return null!; // Unreadable metadata is skipped before the iterator fails.
            throw new InvalidOperationException("Enumeration failed");
        }
        var installed = new InstalledPackages(Packages);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => installed.GetStoreAppsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnreadablePackage_IsSkipped()
    {
        var installed = new InstalledPackages(() => [null!]);

        Assert.Empty(await installed.GetStoreAppsAsync(TestContext.Current.CancellationToken));
    }

    // Bug 19: versions were ordered as strings, so 10.0 sorted below 9.0.
    [Fact]
    public void LatestPerFamily_ComparesVersionsNumerically()
    {
        var latest = Assert.Single(InstalledPackages.LatestPerFamily([
            Package("Contoso.App_8wekyb3d8bbwe", "9.0.0.0"),
            Package("Contoso.App_8wekyb3d8bbwe", "10.0.0.0"),
        ]));

        Assert.Equal(new Version(10, 0, 0, 0), latest.Version);
    }

    [Fact]
    public void LatestPerFamily_GroupsFamilyNamesCaseInsensitively()
    {
        var latest = InstalledPackages.LatestPerFamily([
            Package("Contoso.App_8wekyb3d8bbwe", "1.0.0.0"),
            Package("contoso.app_8WEKYB3D8BBWE", "2.0.0.0"),
            Package("Fabrikam.App_8wekyb3d8bbwe", "1.0.0.0"),
        ]);

        Assert.Equal(2, latest.Count);
        Assert.Equal(new Version(2, 0, 0, 0), latest.Single(p => p.PackageFamilyName.StartsWith('c')).Version);
    }

    [Theory]
    [InlineData(ProcessorArchitecture.X64, "x64")]
    [InlineData(ProcessorArchitecture.X86, "x86")]
    [InlineData(ProcessorArchitecture.X86OnArm64, "x86")]
    [InlineData(ProcessorArchitecture.Arm64, "arm64")]
    [InlineData(ProcessorArchitecture.Neutral, null)]
    [InlineData(ProcessorArchitecture.Unknown, null)]
    public void ArchitectureMapsToTheRidUsedForDownloads(ProcessorArchitecture architecture, string? expected) =>
        Assert.Equal(expected, InstalledPackages.ToArchRid(architecture));
}
