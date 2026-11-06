using Raven.Core.Jobs;

namespace Raven.Core.Downloads;

/// <summary>
/// Downloads a resolved file tree (dependencies first) into a main-package folder within each app folder under
/// <see cref="PackageDownloaderOptions.DownloadsRoot"/>: the <see cref="DownloadPlanner"/> decides
/// what each file needs, and the <see cref="FileFetcher"/> fetches it. Files whose current bytes
/// match the published digest are reused; otherwise a block-map delta is applied when available,
/// else a full download.
/// </summary>
internal sealed class PackageDownloader(IDownloadRecordStore records, DownloadPlanner planner, FileFetcher fetcher)
    : IPackageDownloader
{
    public async Task<PackageDownloadResult> DownloadAsync(
        FileEntry entry,
        DownloadRecordSnapshot record,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        var plan = planner.Plan(entry, record);
        var totalFiles = Math.Max(1, plan.Files.Count);
        reporter.DownloadStarted(totalFiles);

        PackageDownloadResult Stopped(PackageDownloadOutcome outcome, Exception? error = null) =>
            new(outcome, plan.DownloadDirectory, plan.DependenciesDirectory, [], Error: error);

        for (var i = 0; i < plan.Files.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
                return Stopped(PackageDownloadOutcome.Cancelled);

            reporter.FileStarted(i + 1, totalFiles);
            var file = plan.Files[i];

            if (file.Action == PlannedAction.Reuse)
            {
                // The record describes the last successful download, not necessarily the bytes
                // still on disk. Check again before bypassing the fetcher's hash verification.
                try
                {
                    if (await FileHash.MatchesAsync(file.TargetPath, file.ExpectedHash, null, cancellationToken).ConfigureAwait(false))
                    {
                        records.FileVerified(record.ProductId, file.TargetPath, file.StoredHash, file.IsMain);
                        continue;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Stopped(PackageDownloadOutcome.Cancelled);
                }
            }

            // The file is about to be overwritten: clear any previously persisted hash, so a past
            // successful hash can't survive into a partial or failed attempt and cause a false reuse later.
            records.ForgetFile(record.ProductId, file.TargetPath);

            var fetched = await fetcher.FetchAsync(file, record.ProductId, reporter, cancellationToken).ConfigureAwait(false);
            if (fetched.Outcome != PackageDownloadOutcome.Completed)
                return Stopped(fetched.Outcome, fetched.Error);

            // Only now that the file is on disk and verified is its hash recorded; recording it earlier would
            // let an interrupted download be skipped as complete.
            records.FileVerified(record.ProductId, file.TargetPath, file.ExpectedHash, file.IsMain);
        }

        reporter.DownloadCompleted();

        return new(
            PackageDownloadOutcome.Completed,
            plan.DownloadDirectory,
            plan.DependenciesDirectory,
            plan.DependencyPaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            MainPackagePath: plan.MainPackagePath
        );
    }
}
