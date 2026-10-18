namespace Raven.Core.Downloads;

/// <summary>How <see cref="PackageDownloader"/> stores and retries downloads.</summary>
public sealed class PackageDownloaderOptions
{
    /// <summary>The folder that gets one subfolder per app. Defaults to <c>RavenPaths.DownloadsDirectory</c>.</summary>
    public string DownloadsRoot { get; set; } = string.Empty;

    /// <summary>Attempts per file, including the first.</summary>
    public int MaxRetriesPerFile { get; set; } = 5;

    /// <summary>An attempt with no progress for this long is aborted and retried.</summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The longest wait between attempts.</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(30);
}
