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

    private PersistentListStore<AutoUpdateRunSummary> Store() => new(_paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo);

    private async Task<AutoUpdateRunner> RunnerAsync(IDeviceConditions conditions)
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        return new AutoUpdateRunner(_settings, locale, conditions,
            (_, _, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("No real update check should run.");
            },
            new NoJobs(), new AutoUpdateHandoverStore(_paths, TimeProvider.System),
            () => Store(), TimeProvider.System, NullLogger<AutoUpdateRunner>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class NoJobs : IAutoUpdateJobs
    {
        public Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No package job should run.");

        public void Discard(string productId) =>
            throw new InvalidOperationException("No package job should run.");
    }

    private sealed class Conditions(bool metered) : IDeviceConditions
    {
        public bool IsOnMeteredConnection() => metered;
        public bool IsBatterySaverOn() => false;
    }
}
