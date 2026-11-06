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
    private int _checks;
    private int _leases;
    private int _leasesReleased;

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

    /// <summary>Replaces the default lease, which is free at once.</summary>
    private Func<CancellationToken, Task<IAsyncDisposable>>? Lease { get; set; }

    /// <summary>Runs as the default lease is released.</summary>
    private Action? OnRelease { get; set; }

    private UpdateCheckResult Check { get; set; } = new([Update("A"), Update("B")], 0, 2);

    private Exception? CheckError { get; set; }

    /// <summary>Each product's job result; a product not listed completes.</summary>
    private Dictionary<string, PackageJobResult> Results { get; } = [];

    /// <summary>Runs inside each job, before it returns its result.</summary>
    private Action<PackageJobRequest>? OnJob { get; set; }

    private static AvailableUpdate Update(string id, bool pending = false) =>
        new($"{id}_pfn", id, $"App {id}", null, "Contoso", "1.0.0.0", "2.0.0.0", null, false, "x64", pending);

    private async Task<AutoUpdateRunner> CreateRunnerAsync()
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        return new AutoUpdateRunner(_settings, locale, _conditions, Lease ?? AcquireLeaseAsync, CheckAsync, JobAsync,
            () => _history, _paths, new FixedTime(Now), _logger);
    }

    private async Task<AutoUpdateRunSummary?> RunAsync() =>
        await (await CreateRunnerAsync()).RunOnceAsync(TestContext.Current.CancellationToken);

    private Task<IAsyncDisposable> AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        _leases++;
        return Task.FromResult<IAsyncDisposable>(new TestLease(() =>
        {
            _leasesReleased++;
            OnRelease?.Invoke();
        }));
    }

    private Task<UpdateCheckResult> CheckAsync(Market market, Lang language, CancellationToken cancellationToken)
    {
        _checks++;
        _checkedLocale = (market, language);
        return CheckError is null ? Task.FromResult(Check) : Task.FromException<UpdateCheckResult>(CheckError);
    }

    private Task<PackageJobResult> JobAsync(PackageJobRequest request, CancellationToken cancellationToken)
    {
        lock (_requests)
            _requests.Add(request);
        OnJob?.Invoke(request);
        return Task.FromResult(Results.GetValueOrDefault(request.ProductId)
            ?? new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered));
    }

    /// <summary>A job's download: one file per product in the background downloads folder.</summary>
    private void WriteDownload(PackageJobRequest request)
    {
        Directory.CreateDirectory(_paths.AutoUpdateDownloadsDirectory);
        File.WriteAllText(Path.Combine(_paths.AutoUpdateDownloadsDirectory, request.ProductId + ".msix"), "");
    }

    [Fact]
    public async Task RunOnce_WhenDisabled_ReturnsNullAndWritesNoHistory()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings();

        Assert.Null(await RunAsync());

        Assert.Equal(0, _history.Saves);
        Assert.Equal(0, _leases);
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
        Assert.Equal(0, _leases);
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
        Assert.Equal(2, _leasesReleased);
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
    public async Task RunOnce_WhileAnotherSessionHoldsTheLease_RecordsSkippedBusy()
    {
        var download = Path.Combine(_paths.AutoUpdateDownloadsDirectory, "in-use.msix");
        Directory.CreateDirectory(_paths.AutoUpdateDownloadsDirectory);
        File.WriteAllText(download, "");
        Lease = async cancellationToken =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The lease is never free.");
        };
        var runner = await CreateRunnerAsync();
        runner.LeaseTimeout = TimeSpan.FromMilliseconds(50);

        var summary = await runner.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AutoUpdateOutcome.SkippedBusy, summary!.Outcome);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.Equal(0, _checks);
        Assert.True(File.Exists(download), "Only the lease holder may empty the downloads folder.");
    }

    [Fact]
    public async Task RunOnce_CancelledMidRun_RecordsCancelledWithCompletedApps()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Results["B"] = new(PackageJobOutcome.Cancelled, PackageJobStage.Download);
        OnJob = request =>
        {
            WriteDownload(request);
            if (request.ProductId == "B")
                cancel.Cancel();
        };
        var runner = await CreateRunnerAsync();

        var summary = await runner.RunOnceAsync(cancel.Token);

        Assert.Equal(AutoUpdateOutcome.Cancelled, summary!.Outcome);
        Assert.Equal(["App A"], summary.Updated);
        Assert.Empty(summary.Failed);
        Assert.Same(summary, Assert.Single(_history.Runs));
        Assert.False(Directory.Exists(_paths.AutoUpdateDownloadsDirectory));
        Assert.Equal(1, _leasesReleased);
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
    public async Task RunOnce_EmptiesItsDownloadsFolder()
    {
        var stale = Path.Combine(_paths.AutoUpdateDownloadsDirectory, "Old App", "old.msix");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "");
        var userDownload = Path.Combine(_paths.DownloadsDirectory, "kept.msix");
        Directory.CreateDirectory(_paths.DownloadsDirectory);
        File.WriteAllText(userDownload, "");
        var staleSeenByAJob = false;
        OnJob = request =>
        {
            if (File.Exists(stale))
                staleSeenByAJob = true;
            WriteDownload(request);
        };
        bool? folderExistedAtRelease = null;
        OnRelease = () => folderExistedAtRelease = Directory.Exists(_paths.AutoUpdateDownloadsDirectory);

        await RunAsync();

        Assert.Equal(2, _requests.Count);
        Assert.False(staleSeenByAJob);
        Assert.False(folderExistedAtRelease);
        Assert.False(Directory.Exists(_paths.AutoUpdateDownloadsDirectory));
        Assert.True(File.Exists(userDownload));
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

    private sealed class TestLease(Action onRelease) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onRelease();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Fixes the clock; timers stay real.</summary>
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
