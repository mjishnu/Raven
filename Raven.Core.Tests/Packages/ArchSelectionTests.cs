using Raven.Core.Packages;

namespace Raven.Core.Tests.Packages;

public class ArchSelectionTests
{
    [Theory]
    [InlineData("arm64", true, new[] { "arm64", "x64", "x86", "neutral" })]
    [InlineData("x64", true, new[] { "x64", "x86", "neutral" })]
    [InlineData("X64", true, new[] { "x64", "x86", "neutral" })]
    [InlineData("x86", true, new[] { "x86", "neutral" })]
    [InlineData("arm64", false, new[] { "arm64", "x64", "x86" })]
    [InlineData("x64", false, new[] { "x64", "x86" })]
    [InlineData("x86", false, new[] { "x86" })]
    public void GetArchPriorities_ReturnsFallbackOrder(string rid, bool packaged, string[] expected) =>
        Assert.Equal(expected, ArchSelection.GetArchPriorities(rid, packaged));

    [Theory]
    [InlineData("Contoso.App_1.0.0.0_arm64__8wekyb3d8bbwe.msix", true, "arm64")]
    [InlineData("setup-aarch64.exe", false, "arm64")]
    [InlineData("Contoso.App_1.0.0.0_x64__abc.appx", true, "x64")]
    [InlineData("installer_amd64.msi", false, "x64")]
    [InlineData("Contoso.App_1.0.0.0_x86__abc.appx", true, "x86")]
    [InlineData("Contoso.App_1.0.0.0_arm__abc.appx", true, "arm")]
    [InlineData("Contoso.Alarm_1.0.0.0_neutral__abc.appx", true, "neutral")] // "arm" inside "Alarm" is not a token
    [InlineData("Contoso.Alarm.exe", false, "x86")]
    [InlineData(null, true, "neutral")]
    [InlineData(null, false, "x86")]
    [InlineData("", true, "neutral")]
    public void ParseArchString_NormalizesArchitecture(string? name, bool packaged, string expected) =>
        Assert.Equal(expected, ArchSelection.ParseArchString(name, packaged));

    private sealed record Candidate(string Name, Version Version);

    private static List<string> Order(string rid, params Candidate[] candidates) =>
        ArchSelection.OrderCandidatesByVersionAndArch(candidates, c => c.Name, c => c.Version, rid, isPackaged: true)
            .Select(c => c.Name)
            .ToList();

    [Fact]
    public void Order_PrefersNativeArchOverNewerFallback() =>
        Assert.Equal("app_x64", Order("x64", new("app_x86", new(2, 0)), new("app_x64", new(1, 0)))[0]);

    [Fact]
    public void Order_PrefersNeutralOnlyWhenStrictlyNewer()
    {
        Assert.Equal("app_neutral", Order("x64", new("app_x64", new(1, 0)), new("app_neutral", new(2, 0)))[0]);
        Assert.Equal("app_x64", Order("x64", new("app_x64", new(1, 0)), new("app_neutral", new(1, 0)))[0]);
    }

    [Fact]
    public void Order_DropsIncompatibleArchitectures() =>
        Assert.Empty(Order("x86", new("app_x64", new(1, 0)), new("app_arm64", new(1, 0))));

    [Fact]
    public void Order_SortsSameArchByVersionDescending() =>
        Assert.Equal(
            ["app_x64_v3", "app_x64_v2", "app_x64_v1"],
            Order("x64", new("app_x64_v1", new(1, 0)), new("app_x64_v3", new(3, 0)), new("app_x64_v2", new(2, 0))));
}
