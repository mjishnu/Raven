using Raven.Core.Packages;

namespace Raven.Core.Tests.Packages;

public class VersionComparisonTests
{
    [Theory]
    [InlineData("1.2.3.4", "1.2.3.3", true)]
    [InlineData("1.2.3.4", "1.2.3.4", false)]
    [InlineData("1.2.3.3", "1.2.3.4", false)]
    [InlineData("0.2.0.0", "0.1.0.0", true)]      // major 0 is treated as 1 for the ratio check
    [InlineData("100.0", "1.0", true)]             // ratio exactly 100 is still comparable
    [InlineData("2018.2.3.3", "0.1.0.1", false)]   // ratio > 100: incompatible schemes
    [InlineData("1.0.0.0", "2018.1.0.0", false)]
    public void IsStoreNewer_ComparesParsableVersions(string store, string installed, bool expected) =>
        Assert.Equal(expected, VersionComparison.IsStoreNewer(store, installed));

    [Theory]
    [InlineData(null, "1.0")]
    [InlineData("1.0", null)]
    [InlineData("", "1.0")]
    [InlineData("  ", "1.0")]
    [InlineData("abc", "1.0")]
    [InlineData("1.0", "x.y")]
    public void IsStoreNewer_ReturnsFalseForMissingOrUnparsable(string? store, string? installed) =>
        Assert.False(VersionComparison.IsStoreNewer(store, installed));
}
