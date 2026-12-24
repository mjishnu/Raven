using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Services;
using Raven.Tests.Settings;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class BackgroundWorkTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-background-work-" + Guid.NewGuid().ToString("N"));
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly MemorySettingsStore _settings = new();
    private readonly DownloadManagerService _downloads;
    private readonly TaskCompletionSource _checkGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BackgroundWorkTests()
    {
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
    }

    public void Dispose()
    {
        _checkGate.TrySetResult();
        _downloads.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private static PackageJobRequest Request(string productId) =>
        new(productId, InstallerType.Packaged, Market.US, Lang.en, Title: productId);

    /// <summary>A pass host whose update check waits for <see cref="_checkGate"/> or cancellation.</summary>
    private async Task<AutoUpdatePassHost> CreatePassesAsync()
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        var paths = new RavenPaths(Path.Combine(_root, "Data"), Path.Combine(_root, "Temp"));
        var runner = new AutoUpdateRunner(_settings, locale, new IdleConditions(), CheckAsync, new NoJobs(),
            new AutoUpdateHandoverStore(paths, TimeProvider.System), () => new MemoryHistoryStore(), TimeProvider.System,
            NullLogger<AutoUpdateRunner>.Instance);
        return new AutoUpdatePassHost(runner, _ => { }, TestLocalizer.Instance, () => true, new NotificationSettingsService(_settings),
            NullLogger<AutoUpdatePassHost>.Instance);
    }

    private async Task<UpdateCheckResult> CheckAsync(Market market, Lang language, CancellationToken cancellationToken)
    {
        await _checkGate.Task.WaitAsync(cancellationToken);
        return new([], 0, 0);
    }

    [Fact]
    public async Task IsBusy_WhenClaimOrPassRunning()
    {
        using var passes = await CreatePassesAsync();
        var work = new BackgroundWork(_downloads, passes, _dispatcher);
        using var cts = new CancellationTokenSource();
        Assert.False(work.IsBusy);

        _downloads.TryBeginJob(Request("one"), cts);
        Assert.True(work.IsBusy);
        _downloads.EndJob("one", cts);
        Assert.False(work.IsBusy);

        // A failed local install keeps its claim through its error dialog; it must not keep Raven running.
        using (_downloads.TryBeginLocalInstall())
            Assert.False(work.IsBusy);

        var pass = passes.RunPassAsync();
        Assert.True(work.IsBusy);
        _checkGate.SetResult();
        await pass.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.False(work.IsBusy);
    }

    [Fact]
    public async Task BecameIdle_RaisedOnceOnLastJobEnd()
    {
        using var passes = await CreatePassesAsync();
        var work = new BackgroundWork(_downloads, passes, _dispatcher);
        var raised = new List<bool>();
        work.BecameIdle += (_, _) => raised.Add(_dispatcher.HasThreadAccess);
        using var one = new CancellationTokenSource();
        using var two = new CancellationTokenSource();

        _downloads.TryBeginJob(Request("one"), one);
        _downloads.TryBeginJob(Request("two"), two);
        _dispatcher.Drain();
        _downloads.EndJob("one", one);
        _dispatcher.Drain();
        Assert.Empty(raised);

        _downloads.EndJob("two", two);
        Assert.Empty(raised); // Not before the UI thread runs.
        _dispatcher.Drain();
        _dispatcher.Drain();
        Assert.Equal([true], raised);

        // A busy period that ends before the UI thread looks still counts once.
        _downloads.TryBeginJob(Request("three"), one);
        _downloads.EndJob("three", one);
        _dispatcher.Drain();
        Assert.Equal([true, true], raised);
    }

    [Fact]
    public async Task BecameIdle_RaisedForWorkStartedBeforeCreation()
    {
        using var passes = await CreatePassesAsync();
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(Request("early"), cts);
        _dispatcher.Drain();

        var work = new BackgroundWork(_downloads, passes, _dispatcher);
        var raised = 0;
        work.BecameIdle += (_, _) => raised++;
        _downloads.EndJob("early", cts);
        _dispatcher.Drain();
        _dispatcher.Drain();

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task CancelAll_CancelsAndCompletesWhenIdle()
    {
        using var passes = await CreatePassesAsync();
        var work = new BackgroundWork(_downloads, passes, _dispatcher);
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(Request("one"), cts);
        // The job ends when its token is cancelled, as PackageJobRunner's would.
        cts.Token.Register(() => _downloads.EndJob("one", cts));
        var pass = passes.RunPassAsync();

        var cancel = work.CancelAllAsync();
        Assert.False(cancel.IsCompleted);
        _dispatcher.Drain(); // CancelDownload runs on the UI thread.
        await cancel.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(cts.IsCancellationRequested);
        Assert.True(pass.IsCompleted);
        Assert.False(work.IsBusy);
    }

    [Fact]
    public async Task CancelAll_ReturnsAfterTimeoutWhenAJobHangs()
    {
        using var passes = await CreatePassesAsync();
        var work = new BackgroundWork(_downloads, passes, _dispatcher);
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(Request("hung"), cts);

        var cancel = work.CancelAllAsync(TimeSpan.FromMilliseconds(200));
        _dispatcher.Drain();
        await cancel.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(cts.IsCancellationRequested);
        Assert.True(work.IsBusy);
        Assert.Equal(TimeSpan.FromSeconds(30), BackgroundWork.CancelWait);
    }

    private sealed class IdleConditions : IDeviceConditions
    {
        public bool IsOnMeteredConnection() => false;

        public bool IsBatterySaverOn() => false;
    }

    private sealed class MemoryHistoryStore : IPersistentListStore<AutoUpdateRunSummary>
    {
        public Task<List<AutoUpdateRunSummary>> LoadAsync() => Task.FromResult(new List<AutoUpdateRunSummary>());

        public Task SaveAsync(List<AutoUpdateRunSummary> items) => Task.CompletedTask;
    }

    private sealed class NoJobs : IAutoUpdateJobs
    {
        public Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(AutoUpdateJobResult.ClaimedElsewhere);

        public void Discard(string productId)
        {
        }
    }
}
