using Raven.Core.Packages;
using StoreListings.Library;
using Version = StoreListings.Library.Version;

namespace Raven.Tests.Downloads;

public class DownloadUrlResolverTests
{
    [Fact]
    public void DistinctNumberedFrameworks_AreBothKept()
    {
        var selected = Select("x64", bypass: false,
            Dep("Microsoft.UI.Xaml.2.7", "7.2208.15002.0", "x64"),
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30001.0", "x64"));

        Assert.Equal(["Microsoft.UI.Xaml.2.7", "Microsoft.UI.Xaml.2.8"], selected.Select(u => u.PackageIdentityName).Order());
    }

    [Fact]
    public void CaseVariantsOfOneIdentity_YieldOneLatestFile()
    {
        var selected = Select("x64", bypass: false,
            Dep("Microsoft.VCLibs.140.00", "14.0.30035.0", "x64"),
            Dep("microsoft.vclibs.140.00", "14.0.33519.0", "x64"));

        Assert.Equal(Version.Parse("14.0.33519.0", null), Assert.Single(selected).Version);
    }

    [Fact]
    public void NormalMode_PrefersNativeArchitectureAtItsLatestVersion()
    {
        var selected = Select("x64", bypass: false,
            Dep("Microsoft.WindowsAppRuntime.1.5", "5001.0.0.0", "x86"),
            Dep("Microsoft.WindowsAppRuntime.1.5", "5000.0.0.0", "x64"),
            Dep("Microsoft.WindowsAppRuntime.1.5", "5001.1.0.0", "x64"),
            Dep("Microsoft.WindowsAppRuntime.1.5", "5002.0.0.0", "neutral"));

        var file = Assert.Single(selected);
        Assert.Contains("_x64_", file.FileName);
        Assert.Equal(Version.Parse("5001.1.0.0", null), file.Version);
    }

    [Fact]
    public void NormalMode_NeverSubstitutesAnotherArchitecture()
    {
        var selected = Select("arm64", bypass: false,
            Dep("Microsoft.VCLibs.140.00", "14.0.1.0", "x86"),
            Dep("Microsoft.VCLibs.140.00", "14.0.1.0", "x64"));

        Assert.Empty(selected);
    }

    [Fact]
    public void NormalMode_UsesANeutralFrameworkWhenThereIsNoNativeOne()
    {
        var selected = Select("x64", bypass: false,
            Dep("Contoso.Framework", "1.0.0.0", "x86"),
            Dep("Contoso.Framework", "1.0.0.0", "neutral"));

        Assert.Contains("_neutral_", Assert.Single(selected).FileName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompatibleArchitectures_AreNeverSelected(bool bypass)
    {
        var selected = Select("x64", bypass,
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30001.0", "arm64"),
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30001.0", "arm"));

        Assert.Empty(selected);
    }

    [Fact]
    public void Bypass_KeepsEverySupportedVariantOfEachIdentity()
    {
        var selected = Select("x64", bypass: true,
            Dep("Microsoft.UI.Xaml.2.7", "7.2208.15002.0", "x64"),
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30001.0", "x64"),
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30002.0", "x86"),
            Dep("Microsoft.UI.Xaml.2.8", "8.2310.30001.0", "arm64"));

        Assert.Equal(
            ["Microsoft.UI.Xaml.2.7_7.2208.15002.0_x64", "Microsoft.UI.Xaml.2.8_8.2310.30001.0_x64", "Microsoft.UI.Xaml.2.8_8.2310.30002.0_x86"],
            selected.Select(u => $"{u.PackageIdentityName}_{u.Version}_{ArchSelection.ParseArchString(u.FileName, isPackaged: true)}").Order());
    }

    [Fact]
    public void ResourceOnlyPackages_AreSkippedWhenAFrameworkFileExists()
    {
        var selected = Select("x64", bypass: false,
            Dep("Microsoft.VCLibs.140.00", "14.0.2.0", "x64", "_language-en"),
            Dep("Microsoft.VCLibs.140.00", "14.0.1.0", "x64"));

        Assert.Equal(Version.Parse("14.0.1.0", null), Assert.Single(selected).Version);
    }

    private static IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> Select(
        string archRid, bool bypass, params FE3Handler.SyncUpdatesResponse.Update[] deps) =>
        DownloadUrlResolver.SelectDependencyUpdates(deps, archRid, includeAllSupportedArchs: bypass);

    private static FE3Handler.SyncUpdatesResponse.Update Dep(string name, string version, string arch, string suffix = "") =>
        new()
        {
            FileName = $"{name}_{version}_{arch}{suffix}__8wekyb3d8bbwe.appx",
            UpdateID = Guid.NewGuid().ToString(),
            RevisionNumber = "1",
            Digest = "digest",
            PackageIdentityName = name,
            Version = Version.Parse(version, null),
            IsFramework = true,
            TargetPlatforms = [],
        };
}
