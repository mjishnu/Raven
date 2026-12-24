namespace Raven.Core.Downloads;

public enum DownloadStatus
{
    Pending = 0,
    Downloading = 1,
    Installing = 2,
    Failed = 4,
    Cancelling = 5,
    Cancelled = 6,
    Completed = 7,
    PendingRestart = 8,
}

