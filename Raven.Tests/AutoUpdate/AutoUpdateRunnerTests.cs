using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Tests.Settings;
using StoreListings.Library;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateRunnerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-autoupdate-runner-" + Guid.NewGuid().ToString("N"));
    private readonly RavenPaths _paths;
    private readonly MemorySettingsStore _settings = new();
    private readonly FakeConditions _conditions = new();
    private readonly MemoryHistoryStore _history = new();
    private readonly ListLogger<AutoUpdateRunner> _logger = new();
    private readonly List<PackageJobRequest> _requests = [];
    private (Market Market, Lang Language)? _checkedLocale;
    private readonly List<string> _discarded = [];
    private int _checks;

    public AutoUpdateRunnerTests()
    {
        _paths = new RavenPaths(Path.Combine(_root, "Data"), Path.Combine(_root, "Temp"));
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
        _settings.Values[RavenSettings.Market.Key] = "GB";
        _settings.Values[RavenSettings.Language.Key] = "fr";
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private UpdateCheckResult Check { get; set; } = new([Update("A"), Update("B")], 0, 2);

    private Exception? CheckError { get; set; }

    /// <summary>Runs inside the update check, before it returns or throws.</summary>
    private Func<CancellationToken, Task>? OnCheck { get; set; }

    /// <summary>Each product's job result; a product not listed completes.</summary>
    private Dictionary<string, PackageJobResult> Results { get; } = [];

    /// <summary>Runs inside each job, before it returns its result.</summary>
    private Action<PackageJobRequest>? OnJob { get; set; }

    /// <summary>Replaces the default job; a null result means another job owns the product.</summary>
    private Func<PackageJobRequest, CancellationToken, Task<PackageJobResult?>>? Job { get; set; }

    /// <summary>Products whose job the user cancels from Downloads.</summary>
    private HashSet<string> CancelledByUser { get; } = [];

    private static AvailableUpdate Update(string id, bool pending = false) =>
        new($"{id}_pfn", id, $"App {id}", null, "Contoso", "1.0.0.0", "2.0.0.0", null, false, "x64", pending);

    private async Task<AutoUpdateRunner> CreateRunnerAsync()
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        return new AutoUpdateRunner(_settings, locale, _conditions, CheckAsync, new FakeJobs(this),
            new AutoUpdateHandoverStore(_paths, new FixedTime(Now)), () => _history, new FixedTime(Now), _logger);
    }

    private async Task<AutoUpdateRunSummary?> RunAsync() =>
        await (await CreateRunnerAsync()).RunOnceAsync(TestContext.Current.CancellationToken);

    private Task<AutoUpdateHandover?> TakeHandoverAsync() =>
        new AutoUpdateHandoverStore(_paths, new FixedTime(Now)).TakeAsync();

    private async Task<UpdateCheckResult> CheckAsync(Market market, Lang language, CancellationToken cancellationToken)
    {
        _checks++;
        _checkedLocale = (market, language);
        if (OnCheck is not null)
            await OnCheck(cancellationToken);

        return CheckError is null ? Check : throw CheckError;
    }

    private async Task<AutoUpdateJobResult> JobAsync(PackageJobRequest request, CancellationToken cancellationToken)
    {
        lock (_requests)
            _requests.Add(request);
        if (CancelledByUser.Contains(request.ProductId))
            return AutoUpdateJobResult.UserCancelled;
        if (Job is not null)
            return await Job(request, cancellationToken) is { } job ? new(job) : AutoUpdateJobResult.ClaimedElsewhere;
        OnJob?.Invoke(request);
        return new(Results.GetValueOrDefault(request.ProductId) ?? CompletedJob());
    }

    private static PackageJobResult CompletedJob() =>
        new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered);

    /// <summary>Waits until the job's token fires, then ends cancelled as a real job does.</summary>
    private static async Task<PackageJobResult?> CancelledWhenAskedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        return new(PackageJobOutcome.Cancelled, PackageJobStage.Download);
    }

    [Fact]
    public async Task RunOnce_WhenDisabled_ReturnsNullAndWritesNoHistory()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings();

        Assert.Null(await RunAsync());

        Assert.Equal(0, _history.Saves);
        Assert.Equal(0, _checks);
    }

    [Theory]
    [InlineData(true, false, AutoUpdateOutcome.SkippedMeteredConnection)]
    [InlineData(false, true, AutoUpdateOutcome.SkippedBatterySaver)]
    public async Task RunOnce_GuardedCondition_SkipsWithoutChecking(bool metered, bool saver, AutoUpdateOutcome outcome)
    {
        _conditions.Metered = metered;
        _conditions.BatterySaver = saver;

        var skipped = await RunAsync();

        Assert.Equal(outcome, skipped!.Outcome);
        Assert.Same(skipped, Assert.Single(_history.Runs));
        Assert.Equal(0, _checks);

        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings
        {
            Enabled = true,
            SkipOnMeteredConnection = !metered,
            SkipOnBatterySaver = !saver,
        };

        var allowed = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, allowed!.Outcome);
        Assert.Equal(1, _checks);
    }

    [Fact]
    public async Task RunOnce_InstallsEachUpdateDeferredForItsInstalledArchitecture()
    {
        var summary = await RunAsync();

        Assert.Equal((Market.GB, Lang.fr), _checkedLocale);
        Assert.Collection(
            _requests.OrderBy(r => r.ProductId, StringComparer.Ordinal),
            a => AssertRequest(a, "A"),
            b => AssertRequest(b, "B"));
        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A", "App B"], summary.Updated);

        static void AssertRequest(PackageJobRequest request, string id)
        {
            Assert.Equal(id, request.ProductId);
            Assert.Equal(InstallerType.Packaged, request.InstallerType);
            Assert.Equal(Market.GB, request.Market);
            Assert.Equal(Lang.fr, request.Language);
            Assert.False(request.DownloadOnly);
            Assert.Equal(InstallPolicy.DeferIfInUse, request.Install.Policy);
            Assert.False(request.Install.ForceUpdateFromAnyVersion);
            Assert.Equal("x64", request.ArchRid);
            Assert.Equal($"App {id}", request.Title);
            Assert.Equal($"{id}_pfn", request.PackageFamilyName);
            Assert.Null(request.VersionTarget);
            Assert.True(request.FreshStoreData);
        }
    }

    [Fact]
    public async Task RunOnce_SkipsExcludedAndAlreadyStagedApps()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true, ExcludedPackageFamilies = ["a_PFN"] };
        Check = new([Update("A"), Update("B", pending: true)], 0, 2);

        var summary = await RunAsync();

        Assert.Empty(_requests);
        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Empty(summary.Updated);
        Assert.Empty(summary.Failed);
    }

    [Fact]
    public async Task RunOnce_WithSelectedFamilies_UpdatesOnlyTheSelectedApp()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = JsonSerializer.Deserialize("""
            {"Enabled":true,"IncludedPackageFamilies":["a_PFN"]}
            """, CoreJsonContext.Default.AutoUpdateSettings);

        var summary = await RunAsync();

        Assert.Equal("A", Assert.Single(_requests).ProductId);
        Assert.Equal(["App A"], summary!.Updated);
        Assert.Empty(summary.Failed);
    }

    [Fact]
    public async Task RunOnce_RecordsUpdatedAndFailedApps()
    {
        Results["A"] = new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.RegistrationDeferred);
        Results["B"] = new(PackageJobOutcome.Failed, PackageJobStage.Download, Error: new HttpRequestException("offline"));

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Equal(["App B"], summary.Failed);
        Assert.Equal(0, summary.UncheckedCount);
        Assert.Equal(Now, summary.FinishedAt);
        Assert.Same(summary, Assert.Single(_history.Runs));
    }

    [Fact]
    public async Task RunOnce_NewerVersionAlreadyInstalled_IsNotAFailure()
    {
        Results["B"] = new(PackageJobOutcome.Failed, PackageJobStage.Install,
            Error: new COMException("", DeploymentErrors.ErrorInstallConflictingPackage));

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Empty(summary.Failed);
    }

    [Fact]
    public async Task RunOnce_AllChecksFailed_RecordsCheckFailed()
    {
        Check = new([], 3, 3);

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.CheckFailed, summary!.Outcome);
        Assert.Equal(3, summary.UncheckedCount);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task RunOnce_CheckThrows_RecordsCheckFailed()
    {
        // A timed-out request also ends in an OperationCanceledException, but nobody cancelled the run.
        foreach (var error in new Exception[] { new HttpRequestException("offline"), new TaskCanceledException("timed out") })
        {
            CheckError = error;

            var summary = await RunAsync();

            Assert.Equal(AutoUpdateOutcome.CheckFailed, summary!.Outcome);
            Assert.Equal(0, summary.UncheckedCount);
        }

        Assert.Empty(_requests);
        Assert.All(_history.Runs, run => Assert.Equal(AutoUpdateOutcome.CheckFailed, run.Outcome));
    }

    [Fact]
    public async Task RunOnce_PartialCheck_CountsUncheckedApps()
    {
        Check = new([Update("A")], 2, 5);

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Equal(2, summary.UncheckedCount);
    }

    [Fact]
    public async Task RunOnce_CancelledMidRun_RecordsCancelledWithCompletedApps()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Results["B"] = new(PackageJobOutcome.Cancelled, PackageJobStage.Download);
        OnJob = request =>
        {
            if (request.ProductId == "B")
                cancel.Cancel();
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(cancel.Token);

        Assert.Equal(AutoUpdateOutcome.Cancelled, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Empty(summary.Failed);
        Assert.Same(summary, Assert.Single(_history.Runs));
    }

    [Fact]
    public async Task RunOnce_JobCancelledWithoutACancelOfTheRun_CountsAsFailed()
    {
        // A timed-out request inside a job ends it Cancelled although nobody cancelled the run.
        Results["B"] = new(PackageJobOutcome.Cancelled, PackageJobStage.Resolve, Error: new TaskCanceledException("timed out"));

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Equal(["App B"], summary.Failed);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("App B"));
    }

    [Fact]
    public async Task RunOnce_KeepsTheTwentyNewestRuns()
    {
        var seeded = Enumerable.Range(1, 20)
            .Select(i => new AutoUpdateRunSummary(Now.AddDays(-i), AutoUpdateOutcome.Completed, [], []))
            .ToList();
        _history.Runs = [.. seeded];

        var summary = await RunAsync();

        Assert.Equal(20, _history.Runs.Count);
        Assert.Same(summary, _history.Runs[0]);
        Assert.Equal(seeded.Take(19), _history.Runs.Skip(1));
    }

    [Fact]
    public async Task RunOnce_HistoryWriteFails_StillReturnsSummary()
    {
        _history.ThrowOnSave = true;

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A", "App B"], summary.Updated);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is IOException);
    }

    [Fact]
    public async Task RunOnce_SkipsProductClaimedElsewhere()
    {
        Check = new([Update("P1"), Update("P2")], 0, 2);
        Job = (request, _) => Task.FromResult(request.ProductId == "P1" ? null : CompletedJob());

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App P2"], summary.Updated);
        Assert.Empty(summary.Failed);
        Assert.DoesNotContain("P1", _discarded);
    }

    [Fact]
    public async Task RunOnce_AppCancelledByUser_IsRecordedCancelledAndThePassCompletes()
    {
        CancelledByUser.Add("B");

        var summary = await RunAsync();

        Assert.Equal(AutoUpdateOutcome.Completed, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Empty(summary.Failed);
        Assert.Equal(["App B"], summary.Cancelled);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.DoesNotContain("B", _discarded);
    }

    [Fact]
    public async Task RunOnce_Handover_KeepsAppCancelledByUserOutOfRemaining()
    {
        Check = new([Update("P1"), Update("P2"), Update("P3")], 0, 3);
        CancelledByUser.Add("P1");
        using var handover = new CancellationTokenSource();
        Job = async (request, cancellationToken) =>
        {
            if (request.ProductId == "P2")
                await handover.CancelAsync();
            return await CancelledWhenAskedAsync(cancellationToken);
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken, handover.Token);

        Assert.Equal(AutoUpdateOutcome.HandedOver, summary!.Outcome);
        var saved = await TakeHandoverAsync();
        Assert.NotNull(saved);
        Assert.Equal(["P2", "P3"], saved.Remaining.Select(update => update.ProductId).Order(StringComparer.Ordinal));
        Assert.Equal(["App P1"], saved.Cancelled);
    }

    [Fact]
    public async Task Resume_MergesAppsCancelledByUser()
    {
        CancelledByUser.Add("P3");
        var handover = new AutoUpdateHandover(Now.AddMinutes(-5), [Update("P2"), Update("P3")], ["App P1"], [], ["App P0"], 0, ["P1"]);
        var runner = await CreateRunnerAsync();

        var summary = await runner.ResumeAsync(handover, TestContext.Current.CancellationToken);

        Assert.Equal(AutoUpdateOutcome.Completed, summary.Outcome);
        Assert.Equal(["App P1", "App P2"], summary.Updated);
        Assert.Equal(["App P0", "App P3"], summary.Cancelled);
    }

    [Fact]
    public async Task RunOnce_DeletesAfterUpdate_WhenEnabled()
    {
        Check = new([Update("P1"), Update("P2"), Update("P3")], 0, 3);
        Results["P2"] = new(PackageJobOutcome.Failed, PackageJobStage.Install,
            Error: new COMException("", DeploymentErrors.ErrorInstallConflictingPackage));
        Results["P3"] = new(PackageJobOutcome.Failed, PackageJobStage.Download, Error: new HttpRequestException("offline"));

        await RunAsync();

        // Updated and already-current apps lose their files; a failed one keeps them for a retry.
        Assert.Equal(["P1", "P2"], _discarded.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RunOnce_KeepsFiles_WhenDeleteAfterUpdateOff()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true, DeleteAfterUpdate = false };

        var summary = await RunAsync();

        Assert.Equal(["App A", "App B"], summary!.Updated);
        Assert.Equal(["A", "B"], summary.UpdatedProductIds);
        Assert.Empty(_discarded);
    }

    [Fact]
    public async Task RunOnce_Handover_SavesRemainingAndSkipsHistory()
    {
        Check = new([Update("P1"), Update("P2"), Update("P3")], 1, 4);
        using var handover = new CancellationTokenSource();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Job = async (request, cancellationToken) =>
        {
            switch (request.ProductId)
            {
                case "P1":
                    firstStarted.SetResult();
                    return CompletedJob();
                case "P2":
                    await firstStarted.Task;
                    await handover.CancelAsync();
                    return await CancelledWhenAskedAsync(cancellationToken);
                default:
                    return await CancelledWhenAskedAsync(cancellationToken);
            }
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken, handover.Token);

        Assert.Equal(AutoUpdateOutcome.HandedOver, summary!.Outcome);
        Assert.Equal(0, _history.Saves);
        Assert.Empty(_history.Runs);
        var saved = await TakeHandoverAsync();
        Assert.NotNull(saved);
        Assert.Equal(Now, saved.CreatedAt);
        Assert.Equal(["P2", "P3"], saved.Remaining.Select(update => update.ProductId));
        Assert.Equal(["App P1"], saved.Updated);
        Assert.Empty(saved.Failed);
        Assert.Equal(1, saved.UncheckedCount);
    }

    [Fact]
    public async Task RunOnce_SelfUpdateCancel_IsCancelledNotHandover()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handover = new CancellationTokenSource();
        Job = async (request, cancellationToken) =>
        {
            if (request.ProductId == "A")
                return CompletedJob();
            await cancel.CancelAsync();
            // A handover signal arriving after the self-update cancel changes nothing.
            await handover.CancelAsync();
            return await CancelledWhenAskedAsync(cancellationToken);
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(cancel.Token, handover.Token);

        Assert.Equal(AutoUpdateOutcome.Cancelled, summary!.Outcome);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.Null(await TakeHandoverAsync());
    }

    [Fact]
    public async Task Resume_InstallsRemainingWithoutCheck_AndMergesSummary()
    {
        // Conditions are not checked again: the pass already started.
        _conditions.Metered = true;
        var handover = new AutoUpdateHandover(Now.AddMinutes(-5), [Update("P2")], ["App P1"], ["App P0"], [], 2, ["P1"]);
        var runner = await CreateRunnerAsync();

        var summary = await runner.ResumeAsync(handover, TestContext.Current.CancellationToken);

        Assert.Equal(0, _checks);
        Assert.Equal("P2", Assert.Single(_requests).ProductId);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.Equal(AutoUpdateOutcome.Completed, summary.Outcome);
        Assert.Equal(["App P1", "App P2"], summary.Updated);
        Assert.Equal(["P1", "P2"], summary.UpdatedProductIds);
        Assert.Equal(["App P0"], summary.Failed);
        Assert.Equal(2, summary.UncheckedCount);
        Assert.Equal(Now, summary.FinishedAt);
        Assert.Equal(["P2"], _discarded);
    }

    [Fact]
    public async Task RunOnce_HandoverDuringCheck_SavesNothingAndRecordsNothing()
    {
        using var handover = new CancellationTokenSource();
        OnCheck = async cancellationToken =>
        {
            await handover.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken, handover.Token);

        Assert.Equal(AutoUpdateOutcome.HandedOver, summary!.Outcome);
        Assert.Empty(_requests);
        Assert.Equal(0, _history.Saves);
        Assert.Null(await TakeHandoverAsync());
    }

    [Theory]
    [InlineData(false, AutoUpdateOutcome.Completed)]
    [InlineData(true, AutoUpdateOutcome.CheckFailed)]
    public async Task RunOnce_HandoverAfterThePassEnded_RecordsTheRunAndSavesNoHandover(bool checkFails, AutoUpdateOutcome outcome)
    {
        using var handover = new CancellationTokenSource();
        // The signal arrives as the check ends with nothing to install, or with an error.
        Check = new([], 0, 2);
        CheckError = checkFails ? new HttpRequestException("offline") : null;
        OnCheck = async _ =>
        {
            await handover.CancelAsync();
            if (CheckError is { } error)
                throw error;
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken, handover.Token);

        Assert.Equal(outcome, summary!.Outcome);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.Null(await TakeHandoverAsync());
    }

    [Fact]
    public async Task Resume_Cancelled_RecordsCancelledWithMergedLists()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Job = async (request, cancellationToken) =>
        {
            if (request.ProductId == "P2")
                return CompletedJob();
            await cancel.CancelAsync();
            return await CancelledWhenAskedAsync(cancellationToken);
        };
        var handover = new AutoUpdateHandover(Now.AddMinutes(-5), [Update("P2"), Update("P3")], ["App P1"], ["App P0"], [], 1, ["P1"]);
        var runner = await CreateRunnerAsync();

        var summary = await runner.ResumeAsync(handover, cancel.Token);

        Assert.Equal(AutoUpdateOutcome.Cancelled, summary.Outcome);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.Equal("App P1", summary.Updated[0]);
        Assert.Subset(new HashSet<string> { "App P1", "App P2" }, summary.Updated.ToHashSet());
        Assert.Equal(["App P0"], summary.Failed);
        Assert.Equal(1, summary.UncheckedCount);
    }

    [Fact]
    public void AutoUpdateSettings_DeleteAfterUpdate_DefaultsTrue_AndMissingFieldReadsTrue()
    {
        Assert.True(new AutoUpdateSettings().DeleteAfterUpdate);
        Assert.True(JsonSerializer.Deserialize("{}", CoreJsonContext.Default.AutoUpdateSettings)!.DeleteAfterUpdate);
    }

    private sealed class FakeConditions : IDeviceConditions
    {
        public bool Metered { get; set; }

        public bool BatterySaver { get; set; }

        public bool IsOnMeteredConnection() => Metered;

        public bool IsBatterySaverOn() => BatterySaver;
    }

    private sealed class MemoryHistoryStore : IPersistentListStore<AutoUpdateRunSummary>
    {
        public List<AutoUpdateRunSummary> Runs { get; set; } = [];

        public int Saves { get; private set; }

        public bool ThrowOnSave { get; set; }

        public Task<List<AutoUpdateRunSummary>> LoadAsync() => Task.FromResult(Runs.ToList());

        public Task SaveAsync(List<AutoUpdateRunSummary> items)
        {
            if (ThrowOnSave)
                return Task.FromException(new IOException("The disk is full."));

            Saves++;
            Runs = [.. items];
            return Task.CompletedTask;
        }
    }

    private sealed class FakeJobs(AutoUpdateRunnerTests owner) : IAutoUpdateJobs
    {
        public Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
            owner.JobAsync(request, cancellationToken);

        public void Discard(string productId)
        {
            lock (owner._discarded)
                owner._discarded.Add(productId);
        }
    }

    /// <summary>Fixes the clock; timers stay real.</summary>
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
