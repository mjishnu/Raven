using Raven.Core.Packages;

namespace Raven.Tests.Packages;

public class Win32AppDiscoveryTests
{
    [Theory]
    [InlineData("""
        "C:\Program Files\App\app.exe",0
        """, @"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\App\app.exe,1", @"C:\App\app.exe")]
    [InlineData("""
        "C:\App, Inc\app.EXE",-1
        """, @"C:\App, Inc\app.EXE")]
    [InlineData(@"  C:\App\app.exe  ", @"C:\App\app.exe")]
    [InlineData("""
        "C:\App\app.exe"
        """, @"C:\App\app.exe")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheDisplayIcon_IsCleanedToAnExecutablePath(string? raw, string? expected) =>
        Assert.Equal(expected, Win32AppDiscovery.CleanExePath(raw));

    [Theory]
    [InlineData(".ico")]
    [InlineData(".dll")]
    [InlineData(".lnk")]
    [InlineData(".url")]
    [InlineData(".exe.config")]
    public void DisplayIconFallback_RejectsNonExecutablesEvenWhenTheFileExists(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("raven-icon-tests-");
        var path = Path.Combine(directory.FullName, "app" + extension);
        try
        {
            File.WriteAllText(path, "icon resource");

            Assert.Null(Win32AppDiscovery.CleanExePath($"\"{path}\",0"));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("Notepads", "Notepads App", true)]
    [InlineData("Notepads App 2", "notepads", false)]
    [InlineData("Git", "Adobe Digital Editions", false)]
    [InlineData("7-Zip", "7-Zip 23.01 (x64)", true)]
    [InlineData("7-Zip", "7-zip", true)]
    [InlineData("Git", "GitHub", false)]
    [InlineData("Git", "GIT-2", true)]
    [InlineData("Git", "Git２", false)]
    [InlineData("Git", "Gitα", false)]
    [InlineData("Notepads", "Other", false)]
    [InlineData("", "Other", false)]
    public void NamesMatchOnlyAtTheTitleBoundary(string expected, string actual, bool match) =>
        Assert.Equal(match, Win32AppDiscovery.IsAppNameMatch(expected, actual));

    [Fact]
    public async Task ALaunchWithoutAName_FailsWithoutTouchingTheRegistry()
    {
        var result = await new Win32AppDiscovery().TryLaunchDetailedAsync(" ");

        Assert.False(result.Success);
        Assert.Equal(Win32AppDiscovery.LaunchFailureReason.AppNameMissing, result.FailureReason);
    }
}
