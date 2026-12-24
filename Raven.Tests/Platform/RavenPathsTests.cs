using Raven.Core.Platform;

namespace Raven.Tests.Platform;

public class RavenPathsTests
{
    // Existing installs keep their data only while these locations stay the same.
    [Fact]
    public void DefaultPaths_AreTheLocationsEarlierVersionsUsed()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var paths = new RavenPaths();

        Assert.Equal(Path.Combine(localAppData, "Raven"), paths.DataRoot);
        Assert.Equal(Path.Combine(localAppData, "Raven", "ApplicationData", "LocalSettings.json"), paths.LocalSettingsFile);
        Assert.Equal(Path.Combine(localAppData, "Raven", "ApplicationData", "Downloads.json"), paths.DownloadsFile);
        Assert.Equal(Path.Combine(localAppData, "Raven", "Downloads"), paths.DownloadsDirectory);
        Assert.Equal(Path.Combine(localAppData, "Raven", "Logs"), paths.LogDirectory);
        Assert.Equal(Path.Combine(localAppData, "Raven", "Logs", "runtime-.log"), paths.RuntimeLogFile);
        Assert.Equal(Path.Combine(Path.GetTempPath(), "Raven", "custom-install"), paths.CustomInstallWorkDirectory);
    }

    [Fact]
    public void EveryPath_IsUnderItsRoot()
    {
        var paths = new RavenPaths(@"C:\data\Raven", @"C:\temp\Raven");

        Assert.All(
            [paths.ApplicationDataDirectory, paths.LocalSettingsFile, paths.DownloadsFile, paths.DownloadsDirectory,
             paths.LogDirectory, paths.CrashLogFile, paths.InstallLogFile],
            p => Assert.StartsWith(@"C:\data\Raven\", p));
        Assert.StartsWith(@"C:\temp\Raven\", paths.CustomInstallWorkDirectory);
    }

    [Fact]
    public void AutoUpdatePaths_AreUnderTheirRoots()
    {
        var paths = new RavenPaths(@"C:\d", @"C:\t");

        Assert.Equal(@"C:\d\ApplicationData\AutoUpdateHistory.json", paths.AutoUpdateHistoryFile);
        Assert.Equal(@"C:\d\ApplicationData\AutoUpdateHandover.json", paths.AutoUpdateHandoverFile);
    }
}
