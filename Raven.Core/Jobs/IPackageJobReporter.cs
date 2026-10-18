namespace Raven.Core.Jobs;

/// <summary>
/// Receives a package job's progress. Calls come from background threads; implementations marshal
/// to the UI themselves. <see cref="Finished"/> is always the last call.
/// </summary>
public interface IPackageJobReporter
{
    void ResolveStarted();

    void ResolveEnded();

    void DownloadStarted(int fileCount);

    /// <param name="fileIndex">1-based index of the file now downloading.</param>
    void FileStarted(int fileIndex, int fileCount);

    /// <summary>Byte progress of the current file, throttled to at most 4 calls per second.</summary>
    void DownloadProgress(int percent, long receivedBytes, long totalBytes);

    /// <param name="attempt">1-based attempt number.</param>
    void RetryScheduled(int attempt, int maxAttempts);

    /// <summary>No bytes arrived for the stall timeout; the attempt is being aborted.</summary>
    void Stalled();

    /// <summary>The job's cancellation token fired; the job ends at its next cancellation point.</summary>
    void CancellationRequested();

    /// <summary>Every file downloaded successfully.</summary>
    void DownloadCompleted();

    void InstallStarted();

    /// <summary>Install progress 0–100, throttled.</summary>
    void InstallProgress(int percent);

    void Finished(PackageJobResult result);
}
