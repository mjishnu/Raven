namespace Raven.Core.Platform;

/// <summary>
/// Every file and folder Raven keeps on disk. Data lives under <c>%LOCALAPPDATA%\Raven</c>; scratch
/// work for custom installs under <c>%TEMP%\Raven</c>. The host registers one instance; tests pass
/// their own roots.
/// </summary>
public sealed class RavenPaths
{
    public RavenPaths()
        : this(Path.Combine(LocalAppDataOrBaseDirectory(), "Raven"), Path.Combine(Path.GetTempPath(), "Raven"))
    {
    }

    public RavenPaths(string dataRoot, string tempRoot)
    {
        DataRoot = dataRoot;
        ApplicationDataDirectory = Path.Combine(dataRoot, "ApplicationData");
        LocalSettingsFile = Path.Combine(ApplicationDataDirectory, "LocalSettings.json");
        DownloadsFile = Path.Combine(ApplicationDataDirectory, "Downloads.json");
        AutoUpdateHistoryFile = Path.Combine(ApplicationDataDirectory, "AutoUpdateHistory.json");
        AutoUpdateHandoverFile = Path.Combine(ApplicationDataDirectory, "AutoUpdateHandover.json");
        DownloadsDirectory = Path.Combine(dataRoot, "Downloads");
        LogDirectory = Path.Combine(dataRoot, "Logs");
        CustomInstallWorkDirectory = Path.Combine(tempRoot, "custom-install");
    }

    /// <summary><c>%LOCALAPPDATA%\Raven</c>.</summary>
    public string DataRoot { get; }

    public string ApplicationDataDirectory { get; }

    public string LocalSettingsFile { get; }

    public string DownloadsFile { get; }

    /// <summary>The summaries of recent background update runs, written only by the owner process.</summary>
    public string AutoUpdateHistoryFile { get; }

    /// <summary>What a headless pass left for the UI owner that took over from it.</summary>
    public string AutoUpdateHandoverFile { get; }

    /// <summary>The default root for downloaded packages (one folder per app).</summary>
    public string DownloadsDirectory { get; }

    public string LogDirectory { get; }

    public string RuntimeLogFile => Path.Combine(LogDirectory, "runtime-.log");

    public string CrashLogFile => Path.Combine(LogDirectory, "crash-.log");

    public string InstallLogFile => Path.Combine(LogDirectory, "install-.log");

    /// <summary>Where custom (loose) installs extract packages before moving them into place.</summary>
    public string CustomInstallWorkDirectory { get; }

    public string EnsureLogDirectory()
    {
        Directory.CreateDirectory(LogDirectory);
        return LogDirectory;
    }

    private static string LocalAppDataOrBaseDirectory()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        );

        return string.IsNullOrWhiteSpace(localAppData) ? AppContext.BaseDirectory : localAppData;
    }
}
