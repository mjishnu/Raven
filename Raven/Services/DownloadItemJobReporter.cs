using Microsoft.UI.Dispatching;
using Raven.Core.Jobs;
using Raven.Helpers;
using Raven.Models;

namespace Raven.Services;

/// <summary>
/// Turns <see cref="PackageJobRunner"/> events into <see cref="DownloadItem"/> state: status,
/// progress, the animated status dots and localized text. One instance per job.
/// </summary>
public sealed class DownloadItemJobReporter : IPackageJobReporter
{
    private readonly DownloadManagerService _downloads;
    private readonly DownloadItem _item;
    private readonly DispatcherQueue _dispatcher;
    private readonly DownloadItemStatusAnimator _animator;

    /// <param name="item">The job's item as returned by <see cref="DownloadManagerService.AddDownload"/>.
    /// Off the UI thread, AddDownload inserts the item into the list later, so it is passed in rather
    /// than looked up.</param>
    public DownloadItemJobReporter(DownloadManagerService downloads, DownloadItem item, DispatcherQueue dispatcher)
    {
        _downloads = downloads;
        _item = item;
        _dispatcher = dispatcher;
        _animator = new DownloadItemStatusAnimator(dispatcher);
    }

    public void ResolveStarted() => _dispatcher.RunOnUIThread(() =>
    {
        _downloads.SetStatus(_item, DownloadStatus.Pending);
        _item.Progress = 0;
        _item.DisplayDetailsText = string.Empty;
        _animator.Start(_item, "Download_Status_Fetching".GetLocalized());
    });

    public void ResolveEnded() => _animator.Stop(_item);

    public void DownloadStarted(int fileCount) => _dispatcher.RunOnUIThread(() =>
    {
        _item.DisplayDetailsText = string.Empty;
        _downloads.SetStatus(_item, DownloadStatus.Downloading);
        _animator.Start(_item, DownloadingFilesText(1, fileCount));
    });

    public void FileStarted(int fileIndex, int fileCount) =>
        _animator.UpdateBase(_item, DownloadingFilesText(fileIndex, fileCount));

    public void DownloadProgress(int percent, long receivedBytes, long totalBytes)
    {
        var details = $"{percent}% • {FormatBytes(receivedBytes)} / {FormatBytes(totalBytes)}";
        _dispatcher.RunOnUIThread(() =>
        {
            _item.Progress = percent;
            _item.DisplayDetailsText = details;
        });
    }

    public void RetryScheduled(int attempt, int maxAttempts)
    {
        var text = "Download_Status_Retry".GetLocalizedFormat(attempt, maxAttempts);
        _dispatcher.RunOnUIThread(() => _item.DisplayDetailsText = text);
    }

    public void Stalled() =>
        _dispatcher.RunOnUIThread(() => _item.DisplayDetailsText = "Download_Status_NoProgress".GetLocalized());

    public void CancellationRequested() => _animator.UpdateBase(_item, "Status_Cancelling".GetLocalized());

    public void DownloadCompleted() => _dispatcher.RunOnUIThread(() =>
    {
        _animator.Stop(_item);
        _item.DisplayDetailsText = string.Empty;
        _item.Progress = 100;
    });

    public void InstallStarted() => _dispatcher.RunOnUIThread(() =>
    {
        _downloads.SetStatus(_item, DownloadStatus.Installing);
        _item.Progress = 0;
        _animator.Start(_item, "Status_Installing".GetLocalized());
    });

    public void InstallProgress(int percent) => _dispatcher.RunOnUIThread(() => _item.Progress = percent);

    public void Finished(PackageJobResult result) => _dispatcher.RunOnUIThread(() =>
    {
        // Apply the stored error before Failed so subscribers see it with the terminal status.
        if (ErrorToStore(result) is { } error)
            _downloads.SetLastError(_item.ProductId, error);

        _animator.Stop(_item);
        if (result.Stage == PackageJobStage.Download && result.Outcome != PackageJobOutcome.Completed)
            _item.DisplayDetailsText = string.Empty;
        _downloads.SetStatus(_item, result.Outcome switch
        {
            PackageJobOutcome.Completed => DownloadStatus.Completed,
            PackageJobOutcome.Cancelled => DownloadStatus.Cancelled,
            _ => DownloadStatus.Failed,
        });
    });

    /// <summary>
    /// The failure the item keeps for its retry prompt and the Updates banner: a failed download or
    /// install. A missing main package re-downloads instead; resolve failures are shown as a message;
    /// an unexpected fault is kept only for the Updates banner.
    /// </summary>
    private Exception? ErrorToStore(PackageJobResult result) => result switch
    {
        { Outcome: not PackageJobOutcome.Failed } or { Error: null } => null,
        { Unexpected: true } => _item.IsFromUpdateFlow ? result.Error : null,
        { Stage: PackageJobStage.Download } => result.Error,
        { Stage: PackageJobStage.Install, Error: not PackageDownloadException { Failure: PackageDownloadFailure.MissingPackage } } => result.Error,
        _ => null,
    };

    private static string DownloadingFilesText(int fileIndex, int fileCount) =>
        "Download_Status_DownloadingFiles".GetLocalizedFormat(
            fileIndex,
            fileCount,
            fileCount == 1 ? "Download_File".GetLocalized() : "Download_Files".GetLocalized()
        );

    private static string FormatBytes(long bytes)
    {
        const double KB = 1024d;
        const double MB = KB * 1024d;
        const double GB = MB * 1024d;
        const double TB = GB * 1024d;

        if (bytes >= TB)
            return $"{bytes / TB:0.#} TB";
        if (bytes >= GB)
            return $"{bytes / GB:0.#} GB";
        if (bytes >= MB)
            return $"{bytes / MB:0.#} MB";
        if (bytes >= KB)
            return $"{bytes / KB:0.#} KB";
        return $"{bytes} B";
    }
}
