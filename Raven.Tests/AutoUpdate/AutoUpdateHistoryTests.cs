using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Tests.Settings;
using StoreListings.Library;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-history-" + Guid.NewGuid().ToString("N"));
    private readonly RavenPaths _paths;
    private readonly MemorySettingsStore _settings = new();

    public AutoUpdateHistoryTests()
    {
        _paths = new RavenPaths(_root, Path.Combine(_root, "Temp"));
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
    }

    [Fact]
    public async Task ReusedRunner_ReopensHistoryAndKeepsOtherRunnersSkippedAndCancelledRuns()
    {
        var skipped = await RunnerAsync(new Conditions(true));
        var cancelled = await RunnerAsync(new Conditions(false));
        await using var heldUpdateLease = await FileLeaseAsync(_paths.UpdateSessionLockFile);

        var first = await skipped.RunOnceAsync(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var second = await cancelled.RunOnceAsync(cancellation.Token);
        var third = await skipped.RunOnceAsync(TestContext.Current.CancellationToken);

        var runs = await Store().LoadAsync();
        Assert.Equal(3, runs.Count);
        Assert.Equal([AutoUpdateOutcome.SkippedMeteredConnection, AutoUpdateOutcome.Cancelled, AutoUpdateOutcome.SkippedMeteredConnection],
            runs.Select(run => run.Outcome));
        Assert.Equal([third!.FinishedAt, second!.FinishedAt, first!.FinishedAt], runs.Select(run => run.FinishedAt));
    }

    [Fact]
    public async Task HistoryAppend_WaitsForSeparateProcessLease_EvenWhenRunWasSkipped()
    {
        var runner = await RunnerAsync(new Conditions(true));
        var historyLock = await FileLeaseAsync(_paths.AutoUpdateHistoryFile + ".lock");
        var pending = runner.RunOnceAsync(TestContext.Current.CancellationToken);
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);
            Assert.False(File.Exists(_paths.AutoUpdateHistoryFile));
        }
        finally
        {
            await historyLock.DisposeAsync();
        }

        var summary = await pending;
        Assert.Equal(summary!.FinishedAt, Assert.Single(await Store().LoadAsync()).FinishedAt);
    }

    [Fact]
    public async Task OverlappingSkippedRunners_AppendEveryRun()
    {
        var runners = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => RunnerAsync(new Conditions(true))));

        await Task.WhenAll(runners.Select(runner => runner.RunOnceAsync(TestContext.Current.CancellationToken)));

        Assert.Equal(12, (await Store().LoadAsync()).Count);
    }

    [Fact]
    public async Task OlderFinishedRun_WaitingForHistoryLease_DoesNotDisplaceTheNewestRuns()
    {
        var earlierTime = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var runner = await RunnerAsync(new Conditions(true), new FixedTime(earlierTime));
        var historyLock = await FileLeaseAsync(_paths.AutoUpdateHistoryFile + ".lock");
        var waiting = runner.RunOnceAsync(TestContext.Current.CancellationToken);
        var newer = Enumerable.Range(1, 20)
            .Select(i => new AutoUpdateRunSummary(earlierTime.AddMinutes(i), AutoUpdateOutcome.Completed, [], []))
            .ToList();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted);
            // The lock holder writes runs that finished while the older summary was waiting.
            await Store().SaveAsync(newer);
        }
        finally
        {
            await historyLock.DisposeAsync();
        }
        await waiting;

        var actual = await Store().LoadAsync();
        Assert.Equal(20, actual.Count);
        Assert.Equal(newer.Select(run => run.FinishedAt).OrderDescending(), actual.Select(run => run.FinishedAt));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private PersistentListStore<AutoUpdateRunSummary> Store() => new(_paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo);

    private async Task<AutoUpdateRunner> RunnerAsync(IDeviceConditions conditions, TimeProvider? time = null)
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        var updateLock = new UpdateSessionLock(_paths, TimeProvider.System);
        return new AutoUpdateRunner(_settings, locale, conditions, updateLock.AcquireAsync,
            (_, _, _) => throw new InvalidOperationException("No real update check should run."),
            (_, _) => throw new InvalidOperationException("No package job should run."),
            () => Store(), _paths, time ?? TimeProvider.System, NullLogger<AutoUpdateRunner>.Instance);
    }

    private async Task<FileStream> FileLeaseAsync(string path)
    {
        Directory.CreateDirectory(_paths.ApplicationDataDirectory);
        return await Task.FromResult(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class Conditions(bool metered) : IDeviceConditions
    {
        public bool IsOnMeteredConnection() => metered;
        public bool IsBatterySaverOn() => false;
    }
}
