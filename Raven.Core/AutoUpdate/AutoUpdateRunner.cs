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
/// One unattended update pass, as the owner process runs it: skip when the device is in a state the
/// user asked to wait out, check for updates, install them through the owner's shared jobs without
/// closing running apps (their new version registers when they next start), then record the run in
/// <c>AutoUpdateHistory.json</c>. A pass handed over to a UI owner leaves what is left in
/// <c>AutoUpdateHandover.json</c> instead, for <see cref="ResumeAsync"/>. It only reads settings and
/// never throws for a cancel.
/// </summary>
public sealed partial class AutoUpdateRunner
{
    private const int MaxConcurrentJobs = 5;
    private const int HistoryLimit = 20;

    private readonly ISettingsStore _settings;
    private readonly ILocaleService _locale;
    private readonly IDeviceConditions _conditions;
    private readonly Func<Market, Lang, CancellationToken, Task<UpdateCheckResult>> _checkForUpdates;
    private readonly IAutoUpdateJobs _jobs;
    private readonly AutoUpdateHandoverStore _handovers;
    private readonly Func<IPersistentListStore<AutoUpdateRunSummary>> _historyStoreFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<AutoUpdateRunner> _logger;

    public AutoUpdateRunner(
        ISettingsStore settings,
        ILocaleService locale,
        IDeviceConditions conditions,
        UpdateChecker checker,
        IAutoUpdateJobs jobs,
        AutoUpdateHandoverStore handovers,
        RavenPaths paths,
        TimeProvider time,
        ILogger<AutoUpdateRunner> logger)
        : this(
            settings,
            locale,
            conditions,
            (market, language, ct) => checker.CheckForUpdatesAsync(null, ct, market, language),
            jobs,
            handovers,
            () => new PersistentListStore<AutoUpdateRunSummary>(paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo),
            time,
            logger)
    {
    }

    internal AutoUpdateRunner(
        ISettingsStore settings,
        ILocaleService locale,
        IDeviceConditions conditions,
        Func<Market, Lang, CancellationToken, Task<UpdateCheckResult>> checkForUpdates,
        IAutoUpdateJobs jobs,
        AutoUpdateHandoverStore handovers,
        Func<IPersistentListStore<AutoUpdateRunSummary>> historyStoreFactory,
        TimeProvider time,
        ILogger<AutoUpdateRunner> logger)
    {
        _settings = settings;
        _locale = locale;
        _conditions = conditions;
        _checkForUpdates = checkForUpdates;
        _jobs = jobs;
        _handovers = handovers;
        _historyStoreFactory = historyStoreFactory;
        _time = time;
        _logger = logger;
    }

    /// <param name="cancellationToken">Cancels the pass, which is then recorded as cancelled.</param>
    /// <param name="handover">
    /// Hands the pass to a UI owner: what is left is saved for <see cref="ResumeAsync"/>, nothing is
    /// recorded, and the outcome is <see cref="AutoUpdateOutcome.HandedOver"/>. A cancel of the pass wins.
    /// </param>
    /// <returns>Null when automatic updates are off; nothing is recorded then.</returns>
    public async Task<AutoUpdateRunSummary?> RunOnceAsync(CancellationToken cancellationToken, CancellationToken handover = default)
    {
        var preferences = await _settings.GetAsync(RavenSettings.AutoUpdate).ConfigureAwait(false);
        if (!preferences.Enabled)
        {
            LogDisabled();
            return null;
        }

        RunResult run;
        if (preferences.SkipOnMeteredConnection && _conditions.IsOnMeteredConnection())
        {
            run = new(AutoUpdateOutcome.SkippedMeteredConnection);
        }
        else if (preferences.SkipOnBatterySaver && _conditions.IsBatterySaverOn())
        {
            run = new(AutoUpdateOutcome.SkippedBatterySaver);
        }
        else
        {
            using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handover);
            run = await CheckAndInstallAsync(preferences, pass.Token).ConfigureAwait(false);
            // Only a pass the handover cut off is handed over; one that had already ended is recorded.
            if (run.Outcome == AutoUpdateOutcome.Cancelled
                && handover.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                return await HandOverAsync(run).ConfigureAwait(false);
        }

        return await FinishAsync(run).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes a pass a headless owner handed over: no device conditions and no update check, only
    /// the apps it left. The one recorded entry merges what the headless part did.
    /// </summary>
    public async Task<AutoUpdateRunSummary> ResumeAsync(AutoUpdateHandover handover, CancellationToken cancellationToken)
    {
        var preferences = await _settings.GetAsync(RavenSettings.AutoUpdate).ConfigureAwait(false);
        var resumed = await InstallAllAsync(handover.Remaining, preferences, cancellationToken).ConfigureAwait(false);
        return await FinishAsync(resumed with
        {
            Updated = (string[])[.. handover.Updated, .. resumed.Updated],
            UpdatedProductIds = (string[])[.. handover.UpdatedProductIds, .. resumed.UpdatedProductIds],
            Failed = (string[])[.. handover.Failed, .. resumed.Failed],
            Cancelled = (string[])[.. handover.Cancelled, .. resumed.Cancelled],
            UncheckedCount = handover.UncheckedCount,
        }).ConfigureAwait(false);
    }

    private async Task<RunResult> CheckAndInstallAsync(AutoUpdateSettings preferences, CancellationToken cancellationToken)
    {
        UpdateCheckResult check;
        try
        {
            check = await _checkForUpdates(_locale.Market, _locale.Language, cancellationToken).ConfigureAwait(false);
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

        var run = await InstallAllAsync(candidates, preferences, cancellationToken).ConfigureAwait(false);
        return run with { UncheckedCount = check.FailedCount };
    }

    private async Task<RunResult> InstallAllAsync(
        IReadOnlyList<AvailableUpdate> candidates, AutoUpdateSettings preferences, CancellationToken cancellationToken)
    {
        // Nothing to do: the pass is complete even if a cancel arrives now.
        if (candidates.Count == 0)
            return new(AutoUpdateOutcome.Completed);

        var market = _locale.Market;
        var language = _locale.Language;

        // Each job writes only its own slot, so parallel jobs need no lock. Jobs a cancel of the pass
        // kept from starting stay NotRun.
        var verdicts = new JobVerdict[candidates.Count];
        var cancelled = false;
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, candidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentJobs, CancellationToken = cancellationToken },
                async (index, ct) => verdicts[index] = await InstallAsync(candidates[index], preferences, market, language, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        List<string> updated = [];
        List<string> updatedProductIds = [];
        List<string> failed = [];
        List<string> cancelledByUser = [];
        List<AvailableUpdate> remaining = [];
        for (var i = 0; i < candidates.Count; i++)
        {
            switch (verdicts[i])
            {
                case JobVerdict.Updated:
                    updated.Add(candidates[i].Title);
                    updatedProductIds.Add(candidates[i].ProductId);
                    break;
                case JobVerdict.Failed:
                    failed.Add(candidates[i].Title);
                    break;
                // Concluded for this pass, so not left for a resume; the next pass checks it afresh.
                case JobVerdict.CancelledByUser:
                    cancelledByUser.Add(candidates[i].Title);
                    break;
                case JobVerdict.NotRun:
                    remaining.Add(candidates[i]);
                    break;
                case JobVerdict.Cancelled:
                    cancelled = true;
                    remaining.Add(candidates[i]);
                    break;
            }
        }

        return new(cancelled ? AutoUpdateOutcome.Cancelled : AutoUpdateOutcome.Completed, updated, failed, cancelledByUser, 0, remaining, updatedProductIds);
    }

    private async Task<JobVerdict> InstallAsync(
        AvailableUpdate update, AutoUpdateSettings preferences, Market market, Lang language, CancellationToken cancellationToken)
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
            PackageFamilyName: update.PackageFamilyName,
            FreshStoreData: true);
        var result = await _jobs.RunAsync(request, cancellationToken).ConfigureAwait(false);
        var verdict = Judge(update, result, cancellationToken);

        if (preferences.DeleteAfterUpdate && verdict is JobVerdict.Updated or JobVerdict.AlreadyCurrent)
            _jobs.Discard(update.ProductId);
        return verdict;
    }

    private JobVerdict Judge(AvailableUpdate update, AutoUpdateJobResult job, CancellationToken cancellationToken)
    {
        if (job.CancelledByUser)
        {
            LogAppCancelledByUser(update.Title);
            return JobVerdict.CancelledByUser;
        }

        var result = job.Job;
        switch (result)
        {
            // Another job, a manual one say, owns the app: the pass leaves it alone.
            case null:
                LogAppClaimedElsewhere(update.Title);
                return JobVerdict.NotRun;

            case { Outcome: PackageJobOutcome.Completed }:
                LogAppUpdated(update.Title, result.IsRegistrationDeferred);
                return JobVerdict.Updated;

            // 0x80073D06: the same or a newer version got installed since the check.
            case { Outcome: PackageJobOutcome.Failed, Stage: PackageJobStage.Install } when DeploymentErrors.IsForceInstallable(result.Error):
                LogAlreadyCurrent(update.Title);
                return JobVerdict.AlreadyCurrent;

            case { Outcome: PackageJobOutcome.Failed }:
                LogAppUpdateFailed(result.Error, update.Title, result.Stage, result.ResolveFailure);
                return JobVerdict.Failed;

            // A job also ends Cancelled when a request inside it timed out; only a cancel of the run counts.
            case { Outcome: PackageJobOutcome.Cancelled } when cancellationToken.IsCancellationRequested:
                return JobVerdict.Cancelled;

            default:
                LogAppUpdateCancelledWithoutRequest(result.Error, update.Title, result.Stage);
                return JobVerdict.Failed;
        }
    }

    /// <summary>Saves what is left for the UI owner. A handed-over pass is not recorded.</summary>
    private async Task<AutoUpdateRunSummary> HandOverAsync(RunResult run)
    {
        var now = _time.GetUtcNow();
        // A handover during the update check leaves no list to finish; the next pass checks again.
        if (run.Remaining.Count > 0 || run.Updated.Count > 0 || run.Failed.Count > 0 || run.Cancelled.Count > 0)
        {
            try
            {
                await _handovers.SaveAsync(new(now, run.Remaining, run.Updated, run.Failed, run.Cancelled, run.UncheckedCount, run.UpdatedProductIds)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LogHandoverSaveFailed(error);
            }
        }

        LogHandedOver(run.Remaining.Count, run.Updated.Count, run.Failed.Count);
        return new AutoUpdateRunSummary(now, AutoUpdateOutcome.HandedOver, run.Updated, run.Failed, run.UncheckedCount, run.Cancelled, run.UpdatedProductIds);
    }

    private async Task<AutoUpdateRunSummary> FinishAsync(RunResult run)
    {
        var summary = new AutoUpdateRunSummary(_time.GetUtcNow(), run.Outcome, run.Updated, run.Failed, run.UncheckedCount, run.Cancelled, run.UpdatedProductIds);
        await RecordAsync(summary).ConfigureAwait(false);
        LogFinished(summary.Outcome, summary.Updated.Count, summary.Failed.Count, summary.Cancelled.Count, summary.UncheckedCount);
        return summary;
    }

    /// <summary>Puts the run first in the history and keeps the newest runs. Never throws.</summary>
    private async Task RecordAsync(AutoUpdateRunSummary summary)
    {
        IPersistentListStore<AutoUpdateRunSummary> history;
        List<AutoUpdateRunSummary> runs;
        try
        {
            // Each append opens a fresh store, whose file is current; an instance cache can be stale.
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
        runs = [.. runs.Where(run => run is not null).Take(HistoryLimit)];

        try
        {
            await history.SaveAsync(runs).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            LogHistorySaveFailed(error);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Background update: automatic updates are off")]
    private partial void LogDisabled();

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Background update: {Title} is skipped; another job owns it")]
    private partial void LogAppClaimedElsewhere(string title);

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

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Background update finished: {Outcome}, {UpdatedCount} updated, {FailedCount} failed, {CancelledCount} cancelled by the user, {UncheckedCount} unchecked")]
    private partial void LogFinished(AutoUpdateOutcome outcome, int updatedCount, int failedCount, int cancelledCount, int uncheckedCount);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "Background update: {Title} ended cancelled in the {Stage} stage although the run wasn't cancelled; counted as failed")]
    private partial void LogAppUpdateCancelledWithoutRequest(Exception? error, string title, PackageJobStage stage);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Background update handed over: {RemainingCount} left, {UpdatedCount} updated, {FailedCount} failed")]
    private partial void LogHandedOver(int remainingCount, int updatedCount, int failedCount);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Background update: couldn't save the handover, so the rest of the pass is dropped")]
    private partial void LogHandoverSaveFailed(Exception error);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "Background update: {Title} was cancelled by the user; this pass won't try it again")]
    private partial void LogAppCancelledByUser(string title);

    /// <summary>How a run ended, before it is timestamped and recorded.</summary>
    /// <param name="Cancelled">Titles of apps the user cancelled from Downloads.</param>
    /// <param name="Remaining">Apps whose job never ran or was cancelled with the pass.</param>
    /// <param name="UpdatedProductIds">Store IDs of the apps in <paramref name="Updated"/>, in the same order.</param>
    private sealed record RunResult(
        AutoUpdateOutcome Outcome,
        IReadOnlyList<string> Updated,
        IReadOnlyList<string> Failed,
        IReadOnlyList<string> Cancelled,
        int UncheckedCount,
        IReadOnlyList<AvailableUpdate> Remaining,
        IReadOnlyList<string> UpdatedProductIds)
    {
        public RunResult(AutoUpdateOutcome outcome, int uncheckedCount = 0)
            : this(outcome, [], [], [], uncheckedCount, [], [])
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
        CancelledByUser,
    }
}
