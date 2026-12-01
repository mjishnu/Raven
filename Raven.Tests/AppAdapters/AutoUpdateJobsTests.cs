using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Models;
using Raven.Services;
using Raven.Tests.Jobs;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class AutoUpdateJobsTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly DownloadManagerService _downloads;
    private readonly AutoUpdateJobs _jobs;

    public AutoUpdateJobsTests()
    {
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        _jobs = new(_downloads, _h.Runner, new JobSlots(), _dispatcher, NullLogger<AutoUpdateJobs>.Instance);
    }

    public void Dispose() { _downloads.Dispose(); _h.Dispose(); }

    private static PackageJobRequest Request() =>
        new(Harness.ProductId, InstallerType.Packaged, Market.US, Lang.en, Title: "Contoso App");

    [Fact]
    public async Task Run_ReportsClaimedElsewhere_WhenProductAlreadyClaimed()
    {
        using var manual = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(Request(), manual));

        var result = await _jobs.RunAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Same(AutoUpdateJobResult.ClaimedElsewhere, result);
        Assert.False(_h.Resolver.WasCalled);
        Assert.False(manual.IsCancellationRequested);
        _downloads.EndJob(Harness.ProductId, manual);
    }

    [Fact]
    public async Task Run_EndsClaim_AfterJob()
    {
        var result = await _jobs.RunAsync(Request(), TestContext.Current.CancellationToken);
        _dispatcher.Drain();

        Assert.Equal(PackageJobOutcome.Completed, result.Job?.Outcome);
        Assert.Equal(DownloadStatus.Completed, _downloads.GetDownload(Harness.ProductId)!.Status);
        using var next = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(Request(), next));
        _downloads.EndJob(Harness.ProductId, next);
    }

    [Fact]
    public async Task Run_ReportsUserCancelled_WhenUserCancelsFromDownloads()
    {
        _h.Resolver.OnResolve = () =>
        {
            _dispatcher.Execute(() => _downloads.CancelDownload(Harness.ProductId));
            _h.Resolver.LastToken.ThrowIfCancellationRequested();
        };

        var result = await _jobs.RunAsync(Request(), TestContext.Current.CancellationToken);
        _dispatcher.Drain();

        Assert.Same(AutoUpdateJobResult.UserCancelled, result);
        Assert.Equal(DownloadStatus.Cancelled, _downloads.GetDownload(Harness.ProductId)!.Status);
        Assert.Equal(0, _downloads.ActiveJobCount);
    }

    [Fact]
    public async Task Run_ReturnsCancelled_WhenThePassIsCancelled()
    {
        using var pass = new CancellationTokenSource();
        _h.Resolver.OnResolve = () =>
        {
            pass.Cancel();
            _h.Resolver.LastToken.ThrowIfCancellationRequested();
        };

        var result = await _jobs.RunAsync(Request(), pass.Token);

        Assert.Equal(PackageJobOutcome.Cancelled, result.Job?.Outcome);
        Assert.Equal(0, _downloads.ActiveJobCount);
    }

    [Fact]
    public async Task Run_ReportsUserCancelled_WhenUserCancelsWhileWaitingForASlot()
    {
        var slots = new JobSlots();
        var held = new List<IDisposable>();
        for (var i = 0; i < JobSlots.Max; i++)
            held.Add(await slots.EnterAsync(TestContext.Current.CancellationToken));
        var jobs = new AutoUpdateJobs(_downloads, _h.Runner, slots, _dispatcher, NullLogger<AutoUpdateJobs>.Instance);
        try
        {
            var run = jobs.RunAsync(Request(), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            _dispatcher.Execute(() => _downloads.CancelDownload(Harness.ProductId));

            Assert.Same(AutoUpdateJobResult.UserCancelled, await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            _dispatcher.Drain();
            Assert.False(_h.Resolver.WasCalled);
            Assert.Equal(DownloadStatus.Cancelled, _downloads.GetDownload(Harness.ProductId)!.Status);
        }
        finally { held.ForEach(slot => slot.Dispose()); }
    }

    [Fact]
    public async Task Run_ReturnsItsSlot_AfterANormalRun()
    {
        var slots = new JobSlots();
        var jobs = new AutoUpdateJobs(_downloads, _h.Runner, slots, _dispatcher, NullLogger<AutoUpdateJobs>.Instance);

        for (var i = 0; i <= JobSlots.Max; i++)
        {
            var result = await jobs.RunAsync(Request(), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(PackageJobOutcome.Completed, result.Job?.Outcome);
        }
    }

    [Fact]
    public async Task Discard_DoesNotRemoveRow_WhenProductClaimedAgain()
    {
        await _jobs.RunAsync(Request(), TestContext.Current.CancellationToken);
        _dispatcher.Drain();

        _jobs.Discard(Harness.ProductId);
        using var manual = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(Request(), manual));
        _dispatcher.Drain();

        Assert.NotNull(_downloads.GetDownload(Harness.ProductId));
        Assert.False(manual.IsCancellationRequested);
        _downloads.EndJob(Harness.ProductId, manual);
    }

    [Fact]
    public async Task Discard_RemovesRow()
    {
        await _jobs.RunAsync(Request(), TestContext.Current.CancellationToken);
        _dispatcher.Drain();
        Assert.NotNull(_downloads.GetDownload(Harness.ProductId));

        _jobs.Discard(Harness.ProductId);
        _dispatcher.Drain();

        Assert.Null(_downloads.GetDownload(Harness.ProductId));
    }
}
