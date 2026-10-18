using Raven.Core.Packages;

namespace Raven.Core.Tests.Packages;

public class Win32AppDiscoveryTests
{
    [Theory]
    [InlineData("""
        "C:\Program Files\App\app.exe",0
        """, @"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\App\app.exe,1", @"C:\App\app.exe")]
    [InlineData(@"  C:\App\app.exe  ", @"C:\App\app.exe")]
    [InlineData("""
        "C:\App\app.exe"
        """, @"C:\App\app.exe")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheDisplayIcon_IsCleanedToAnExecutablePath(string? raw, string? expected) =>
        Assert.Equal(expected, Win32AppDiscovery.CleanExePath(raw));

    [Theory]
    [InlineData("Notepads", "Notepads App", true)]
    [InlineData("Notepads App 2", "notepads", true)]
    [InlineData("Notepads", "Other", false)]
    [InlineData("", "Other", false)]
    public void NamesMatchWhenEitherContainsTheOther(string expected, string actual, bool match) =>
        Assert.Equal(match, Win32AppDiscovery.IsFuzzyAppNameMatch(expected, actual));

    [Fact]
    public async Task ALaunchWithoutAName_FailsWithoutTouchingTheRegistry()
    {
        var result = await new Win32AppDiscovery().TryLaunchDetailedAsync(" ");

        Assert.False(result.Success);
        Assert.Equal(Win32AppDiscovery.LaunchFailureReason.AppNameMissing, result.FailureReason);
    }
}
