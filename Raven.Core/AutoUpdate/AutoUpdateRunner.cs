using Microsoft.Extensions.Logging;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Core.Updates;
using StoreListings.Library;

namespace Raven.Core.AutoUpdate;

/// <summary>
/// One unattended background update pass, as the scheduled task runs it: skip when the device is in
/// a state the user asked to wait out, take the update-session lease, check for updates, install them
/// without closing running apps (their new version registers when they next start), then record the
/// run in <c>AutoUpdateHistory.json</c>. It only reads settings and never throws for a cancel.
/// </summary>
public sealed partial class AutoUpdateRunner
{
    private const int MaxConcurrentJobs = 2;
    private const int HistoryLimit = 20;

    private readonly ISettingsStore _settings;
    private readonly ILocaleService _locale;
    private readonly IDeviceConditions _conditions;
    private readonly Func<CancellationToken, Task<IAsyncDisposable>> _acquireLease;
    private readonly Func<Market, Lang, CancellationToken, Task<UpdateCheckResult>> _checkForUpdates;
    private readonly Func<PackageJobRequest, CancellationToken, Task<PackageJobResult>> _runJob;
    private readonly Func<IPersistentListStore<AutoUpdateRunSummary>> _historyStoreFactory;
    private readonly RavenPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<AutoUpdateRunner> _logger;

    public AutoUpdateRunner(
        ISettingsStore settings,
        ILocaleService locale,
        IDeviceConditions conditions,
        UpdateSessionLock sessionLock,
        UpdateChecker checker,
        PackageJobRunner jobs,
        RavenPaths paths,
        TimeProvider time,
        ILogger<AutoUpdateRunner> logger)
        : this(
            settings,
            locale,
            conditions,
            sessionLock.AcquireAsync,
            (market, language, ct) => checker.CheckForUpdatesAsync(null, ct, market, language),
            (request, ct) => jobs.RunAsync(request, SilentReporter.Instance, ct),
            () => new PersistentListStore<AutoUpdateRunSummary>(paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo),
            paths,
            time,
            logger)
    {
    }

    internal AutoUpdateRunner(
        ISettingsStore settings,
        ILocaleService locale,
        IDeviceConditions conditions,
        Func<CancellationToken, Task<IAsyncDisposable>> acquireLease,
        Func<Market, Lang, CancellationToken, Task<UpdateCheckResult>> checkForUpdates,
        Func<PackageJobRequest, CancellationToken, Task<PackageJobResult>> runJob,
        Func<IPersistentListStore<AutoUpdateRunSummary>> historyStoreFactory,
        RavenPaths paths,
        TimeProvider time,
        ILogger<AutoUpdateRunner> logger)
    {
        _settings = settings;
        _locale = locale;
        _conditions = conditions;
        _acquireLease = acquireLease;
        _checkForUpdates = checkForUpdates;
        _runJob = runJob;
        _historyStoreFactory = historyStoreFactory;
        _paths = paths;
        _time = time;
        _logger = logger;
    }

    /// <summary>How long to wait for another update session to end before skipping the run.</summary>
    internal TimeSpan LeaseTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <returns>Null when automatic updates are off; nothing is recorded then.</returns>
    public async Task<AutoUpdateRunSummary?> RunOnceAsync(CancellationToken cancellationToken)
    {
        var preferences = await _settings.GetAsync(RavenSettings.AutoUpdate).ConfigureAwait(false);
        if (!preferences.Enabled)
        {
            LogDisabled();
            return null;
        }

        var run = await RunGuardedAsync(preferences, cancellationToken).ConfigureAwait(false);
        return await FinishAsync(run).ConfigureAwait(false);
    }

    private async Task<RunResult> RunGuardedAsync(AutoUpdateSettings preferences, CancellationToken cancellationToken)
    {
        if (preferences.SkipOnMeteredConnection && _conditions.IsOnMeteredConnection())
            return new(AutoUpdateOutcome.SkippedMeteredConnection);
        if (preferences.SkipOnBatterySaver && _conditions.IsBatterySaverOn())
            return new(AutoUpdateOutcome.SkippedBatterySaver);

        IAsyncDisposable lease;
        try
        {
            lease = await AcquireLeaseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Without the caller's cancel, the wait timed out: another update session holds the lease.
            return new(cancellationToken.IsCancellationRequested ? AutoUpdateOutcome.Cancelled : AutoUpdateOutcome.SkippedBusy);
        }

        try
        {
            // Leftovers of a run that was killed. Only the lease holder may touch the folder.
            DeleteDownloads();
            return await CheckAndInstallAsync(preferences, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteDownloads();
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<IAsyncDisposable> AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(LeaseTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        return await _acquireLease(linked.Token).ConfigureAwait(false);
    }

    private async Task<RunResult> CheckAndInstallAsync(AutoUpdateSettings preferences, CancellationToken cancellationToken)
    {
        var market = _locale.Market;
        var language = _locale.Language;

        UpdateCheckResult check;
        try
        {
            check = await _checkForUpdates(market, language, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(AutoUpdateOutcome.Cancelled);
        }
        catch (Exception error)
        {
            // Includes a timed-out request, which is cancelled although the run isn't.
            LogCheckFailed(error);
            return new(AutoUpdateOutcome.CheckFailed);
        }

        if (check.TotalCount > 0 && check.FailedCount == check.TotalCount)
            return new(AutoUpdateOutcome.CheckFailed, check.FailedCount);

        // A staged update already registers when its app next starts.
        var candidates = check.Updates
            .Where(u => !u.IsRegistrationPending && !preferences.IsExcluded(u.PackageFamilyName))
            .ToList();

        // Each job writes only its own slot, so two at once need no lock. Jobs a cancel kept from
        // starting stay NotRun.
        var verdicts = new JobVerdict[candidates.Count];
        var cancelled = false;
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, candidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentJobs, CancellationToken = cancellationToken },
                async (index, ct) => verdicts[index] = await InstallAsync(candidates[index], market, language, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        List<string> updated = [];
        List<string> failed = [];
        for (var i = 0; i < candidates.Count; i++)
        {
            switch (verdicts[i])
            {
                case JobVerdict.Updated:
                    updated.Add(candidates[i].Title);
                    break;
                case JobVerdict.Failed:
                    failed.Add(candidates[i].Title);
                    break;
                case JobVerdict.Cancelled:
                    cancelled = true;
                    break;
            }
        }

        return new(cancelled ? AutoUpdateOutcome.Cancelled : AutoUpdateOutcome.Completed, updated, failed, check.FailedCount);
    }

    private async Task<JobVerdict> InstallAsync(AvailableUpdate update, Market market, Lang language, CancellationToken cancellationToken)
    {
        // Never close a running app: its update is staged and registers when the app next starts.
        var request = new PackageJobRequest(
            update.ProductId,
            InstallerType.Packaged,
            market,
            language,
            Install: new(Policy: InstallPolicy.DeferIfInUse),
            ArchRid: update.InstalledArchRid,
            Title: update.Title,
            PackageFamilyName: update.PackageFamilyName);
        var result = await _runJob(request, cancellationToken).ConfigureAwait(false);

        switch (result.Outcome)
        {
            case PackageJobOutcome.Completed:
                LogAppUpdated(update.Title, result.IsRegistrationDeferred);
                return JobVerdict.Updated;

            // 0x80073D06: the same or a newer version got installed since the check.
            case PackageJobOutcome.Failed when result.Stage == PackageJobStage.Install && DeploymentErrors.IsForceInstallable(result.Error):
                LogAlreadyCurrent(update.Title);
                return JobVerdict.AlreadyCurrent;

            case PackageJobOutcome.Failed:
                LogAppUpdateFailed(result.Error, update.Title, result.Stage, result.ResolveFailure);
                return JobVerdict.Failed;

            // A job also ends Cancelled when a request inside it timed out; only a cancel of the run counts.
            case PackageJobOutcome.Cancelled when cancellationToken.IsCancellationRequested:
                return JobVerdict.Cancelled;

            default:
                LogAppUpdateCancelledWithoutRequest(result.Error, update.Title, result.Stage);
                return JobVerdict.Failed;
        }
    }

    /// <summary>Deletes the background downloads folder and nothing else; a failure is only logged.</summary>
    private void DeleteDownloads()
    {
        var folder = _paths.AutoUpdateDownloadsDirectory;
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LogDownloadsNotDeleted(error, folder);
        }
    }

    private async Task<AutoUpdateRunSummary> FinishAsync(RunResult run)
    {
        var summary = new AutoUpdateRunSummary(_time.GetUtcNow(), run.Outcome, run.Updated, run.Failed, run.UncheckedCount);
        await RecordAsync(summary).ConfigureAwait(false);
        LogFinished(summary.Outcome, summary.Updated.Count, summary.Failed.Count, summary.UncheckedCount);
        return summary;
    }

    /// <summary>Puts the run first in the history and keeps the newest runs. Never throws.</summary>
    private async Task RecordAsync(AutoUpdateRunSummary summary)
    {
        // Skipped/cancelled runs do not hold the update-session lease, and another process may
        // finish after that lease is released. Serialize every read-modify-write separately.
        var historyLease = await AcquireHistoryLeaseAsync().ConfigureAwait(false);
        if (historyLease is null)
            return;
        await using var leaseScope = historyLease.ConfigureAwait(false);

        IPersistentListStore<AutoUpdateRunSummary> history;
        List<AutoUpdateRunSummary> runs;
        try
        {
            // Each append opens a fresh store under the lease; an instance cache can be stale
            // even if all writers take the same file lock.
            history = _historyStoreFactory();
            runs = await history.LoadAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Saving now would replace the recorded runs with this one alone.
            LogHistoryLoadFailed(error);
            return;
        }

        runs.Insert(0, summary);
        // Lease waiters can acquire out of finish order. Keep the newest timestamps even when
        // an older summary only obtains the history lease after a later run was recorded.
        runs = [.. runs.Where(run => run is not null).OrderByDescending(run => run.FinishedAt).Take(HistoryLimit)];

        try
        {
            await history.SaveAsync(runs).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            LogHistorySaveFailed(error);
        }
    }

    private async Task<FileStream?> AcquireHistoryLeaseAsync()
    {
        // Recording survives a caller cancellation, but a locked/unwritable history cannot keep
        // the headless process alive indefinitely.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _time);
        try
        {
            Directory.CreateDirectory(_paths.ApplicationDataDirectory);
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                try
                {
                    return new FileStream(_paths.AutoUpdateHistoryFile + ".lock", FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), _time, timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            LogHistorySaveFailed(error);
            return null;
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Background update: automatic updates are off")]
    private partial void LogDisabled();

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Background update: couldn't delete {Folder}")]
    private partial void LogDownloadsNotDeleted(Exception error, string folder);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Background update: the update check failed")]
    private partial void LogCheckFailed(Exception error);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Background update: updated {Title} (registers when the app next starts: {Deferred})")]
    private partial void LogAppUpdated(string title, bool deferred);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Background update: {Title} is already current; the same or a newer version is installed")]
    private partial void LogAlreadyCurrent(string title);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Background update: {Title} failed in the {Stage} stage (resolve failure: {ResolveFailure})")]
    private partial void LogAppUpdateFailed(Exception? error, string title, PackageJobStage stage, DownloadUrlFailureReason? resolveFailure);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Background update: couldn't read the history, so this run isn't recorded")]
    private partial void LogHistoryLoadFailed(Exception error);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "Background update: couldn't save the history")]
    private partial void LogHistorySaveFailed(Exception error);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Background update finished: {Outcome}, {UpdatedCount} updated, {FailedCount} failed, {UncheckedCount} unchecked")]
    private partial void LogFinished(AutoUpdateOutcome outcome, int updatedCount, int failedCount, int uncheckedCount);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "Background update: {Title} ended cancelled in the {Stage} stage although the run wasn't cancelled; counted as failed")]
    private partial void LogAppUpdateCancelledWithoutRequest(Exception? error, string title, PackageJobStage stage);

    /// <summary>How a run ended, before it is timestamped and recorded.</summary>
    private sealed record RunResult(AutoUpdateOutcome Outcome, IReadOnlyList<string> Updated, IReadOnlyList<string> Failed, int UncheckedCount)
    {
        public RunResult(AutoUpdateOutcome outcome, int uncheckedCount = 0)
            : this(outcome, [], [], uncheckedCount)
        {
        }
    }

    /// <summary>What one app's job came to.</summary>
    private enum JobVerdict
    {
        NotRun,
        Updated,
        AlreadyCurrent,
        Failed,
        Cancelled,
    }

    /// <summary>Nobody watches a background run; each job's result says how it went.</summary>
    private sealed class SilentReporter : IPackageJobReporter
    {
        public static SilentReporter Instance { get; } = new();

        public void ResolveStarted() { }

        public void ResolveEnded() { }

        public void DownloadStarted(int fileCount) { }

        public void FileStarted(int fileIndex, int fileCount) { }

        public void DownloadProgress(int percent, long receivedBytes, long totalBytes) { }

        public void RetryScheduled(int attempt, int maxAttempts) { }

        public void Stalled() { }

        public void CancellationRequested() { }

        public void DownloadCompleted() { }

        public void InstallStarted() { }

        public void InstallProgress(int percent) { }

        public void Finished(PackageJobResult result) { }
    }
}
