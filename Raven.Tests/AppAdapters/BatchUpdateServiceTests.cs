using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Jobs;
using Raven.Tests.Jobs;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class BatchUpdateServiceTests : IDisposable
{
    [Fact]
    public async Task SynchronousLeaseAcquisitionFailure_FinalizesSession()
    {
        using var service = new BatchUpdateService(_h.Runner, _downloads,
            NullLogger<BatchUpdateService>.Instance, _dispatcher, _ => throw new IOException("Lease setup failed"));
        var states = new List<bool>();
        service.SessionChanged += (_, _) => states.Add(service.IsUpdating);
        Task batch = Task.CompletedTask;
        _dispatcher.Execute(() => batch = service.UpdateAppsAsync([_update],
            TestContext.Current.CancellationToken, _ => { }, Market.US, Lang.en));
        await Assert.ThrowsAsync<IOException>(() => batch);
        _dispatcher.Drain();
        Assert.False(service.IsUpdating);
        Assert.Equal([true, false], states);
    }

    [Fact]
    public async Task LeaseDisposalFailure_PublishesFinalStateAndAllowsAnotherSession()
    {
        var lease = new FailingLease();
        using var service = new BatchUpdateService(_h.Runner, _downloads,
            NullLogger<BatchUpdateService>.Instance, _dispatcher, _ => Task.FromResult<IAsyncDisposable>(lease));
        var states = new List<bool>();
        service.SessionChanged += (_, _) => states.Add(service.IsUpdating);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Task batch = Task.CompletedTask;
            _dispatcher.Execute(() => batch = service.UpdateAppsAsync([_update],
                TestContext.Current.CancellationToken, _ => { }, Market.US, Lang.en));
            var error = await Assert.ThrowsAsync<IOException>(() => batch);
            Assert.Equal("Lease disposal failed", error.Message);
            _dispatcher.Drain();
            Assert.False(service.IsUpdating);
            Assert.Equal((attempt + 1) * 2, states.Count);
            Assert.Equal([true, false], states.TakeLast(2));
            Assert.Equal(attempt + 1, lease.Disposals);
        }
    }

    private sealed class FailingLease : IAsyncDisposable
    {
        public int Disposals { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.FromException(new IOException("Lease disposal failed"));
        }
    }

    private readonly Harness _h = new();
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly DownloadManagerService _downloads;
    private readonly UpdateItem _update = new(TestLocalizer.Instance) { ProductId = Harness.ProductId, Title = "Contoso App" };

    public BatchUpdateServiceTests()
    {
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        AddDownload(Harness.ProductId, "Contoso App");
    }

    public void Dispose() { _downloads.Dispose(); _h.Dispose(); }

    // Hold UI updates only after the download record exists, as for a running job.
    private void AddDownload(string productId, string title)
    {
        _downloads.AddDownload(new ProductData
        {
            ProductId = productId,
            Title = title,
            Description = string.Empty,
            PublisherName = string.Empty,
            Logo = new Image(string.Empty, "Transparent", 0, 0),
            Screenshots = [],
            Rating = 0,
            RatingCount = 0,
            InstallerType = InstallerType.Packaged,
        });
        _dispatcher.Drain();
    }

    private Task RunAsync(Action<UpdateItem> onCompleted, IReadOnlyList<UpdateItem>? items = null) =>
        new BatchUpdateService(
            _h.Runner,
            _downloads,
            NullLogger<BatchUpdateService>.Instance, _dispatcher, new UpdateSessionLock(new Raven.Core.Platform.RavenPaths(_h.WorkDir, _h.WorkDir), TimeProvider.System)
        ).UpdateAppsAsync(items ?? [_update], TestContext.Current.CancellationToken, onCompleted, Market.US, Lang.en);

    [Fact]
    public async Task QueuedApp_IsActiveAndHasNoPlaceholderProduct_BeforeASlotOpens()
    {
        var sessionLock = new UpdateSessionLock(new Raven.Core.Platform.RavenPaths(_h.WorkDir, _h.WorkDir), TimeProvider.System);
        await using var held = await sessionLock.AcquireAsync(TestContext.Current.CancellationToken);
        using var service = new BatchUpdateService(_h.Runner, _downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, sessionLock);
        using var cancel = new CancellationTokenSource();
        var queued = new UpdateItem(TestLocalizer.Instance) { ProductId = "queued", Title = "Queued" };
        var batch = service.UpdateAppsAsync([queued], cancel.Token, _ => { }, Market.US, Lang.en);
        try
        {
            _dispatcher.Drain();
            var item = _downloads.GetDownload("queued");
            Assert.NotNull(item);
            Assert.Equal(DownloadStatus.Pending, item.Status);
            Assert.Null(item.ProductInfo);
            Assert.Same(item, queued.Job);
        }
        finally
        {
            cancel.Cancel();
            try { await batch; } catch (OperationCanceledException) { }
            _dispatcher.Drain();
        }
    }

    [Fact]
    public void ReporterCancellationDuringInstall_KeepsInstalling()
    {
        var item = _downloads.GetDownload(Harness.ProductId)!;
        var reporter = new DownloadItemJobReporter(_downloads, item, _dispatcher);
        reporter.InstallStarted();
        reporter.CancellationRequested();
        _dispatcher.Drain();
        Assert.Equal(DownloadStatus.Installing, item.Status);
    }

    [Fact]
    public async Task DeferredUpdate_StaysPendingRestartAfterTheFinalMirroredStatus()
    {
        _h.Installer.Outcome = InstallOutcome.RegistrationDeferred;
        DownloadStatus? completed = null;
        await RunAsync(item => completed = item.Status);
        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.PendingRestart, _update.Status);
        Assert.Equal(DownloadStatus.PendingRestart, completed);
        Assert.Equal(DownloadStatus.PendingRestart, _downloads.GetDownload(Harness.ProductId)!.Status);
        Assert.False(_update.IsCheckboxEnabled);
    }

    [Fact]
    public async Task JoinedBatches_HoldOneLeaseUntilBothFinish()
    {
        var sessionLock = new UpdateSessionLock(new Raven.Core.Platform.RavenPaths(_h.WorkDir, _h.WorkDir), TimeProvider.System);
        using var service = new BatchUpdateService(_h.Runner, _downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, sessionLock);
        using var firstGate = new ManualResetEventSlim();
        using var secondGate = new ManualResetEventSlim();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        _h.Resolver.OnResolve = () =>
        {
            if (Interlocked.Increment(ref count) == 1)
            { firstEntered.SetResult(); firstGate.Wait(TestContext.Current.CancellationToken); }
            else
            { secondEntered.SetResult(); secondGate.Wait(TestContext.Current.CancellationToken); }
        };
        var one = service.UpdateAppsAsync([_update], TestContext.Current.CancellationToken, _ => { }, Market.US, Lang.en);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var two = service.UpdateAppsAsync([new UpdateItem(TestLocalizer.Instance){ ProductId = "joining", Title = "Joining" }], TestContext.Current.CancellationToken, _ => { }, Market.US, Lang.en);
        using var waiting = new CancellationTokenSource();
        Task<IAsyncDisposable>? outsider = null;
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            outsider = sessionLock.AcquireAsync(waiting.Token);
            Assert.False(outsider.IsCompleted);
            firstGate.Set();
            await one;
            Assert.True(service.IsUpdating);
            Assert.False(outsider.IsCompleted);
        }
        finally
        {
            firstGate.Set(); secondGate.Set();
            await Task.WhenAll(one, two);
            waiting.Cancel();
            if (outsider is not null)
            {
                try { await using var lease = await outsider; }
                catch (OperationCanceledException) { }
            }
        }
        Assert.False(service.IsUpdating);
    }

    [Fact]
    public void NewItem_ReceivesItsFirstAndTerminalStatus_BeforeQueuedInsertionIsVisible()
    {
        var dispatcher = new TestUiDispatcher();
        using var downloads = new DownloadManagerService(dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        var item = downloads.AddDownload(new ProductData
        {
            ProductId = Harness.ProductId,
            Title = "Contoso App",
            Description = string.Empty,
            PublisherName = string.Empty,
            Logo = new Image(string.Empty, "Transparent", 0, 0),
            Screenshots = [],
            Rating = 0,
            RatingCount = 0,
            InstallerType = InstallerType.Packaged,
        });
        var statuses = new List<DownloadStatus>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DownloadItem.Status))
                statuses.Add(item.Status);
        };
        var reporter = new DownloadItemJobReporter(downloads, item, dispatcher);

        reporter.ResolveStarted();
        reporter.DownloadProgress(35, 350, 1000);
        reporter.Finished(new(PackageJobOutcome.Cancelled, PackageJobStage.Resolve));
        Assert.Empty(statuses);

        dispatcher.Drain();

        Assert.Equal([DownloadStatus.Pending, DownloadStatus.Cancelled], statuses);
        Assert.Equal(35, item.Progress);
        Assert.NotEmpty(item.DisplayDetailsText);
        Assert.False(item.IsResolving);
    }

    [Fact]
    public async Task Success_ReachesCompletionCallbackWithCompletedStatus_WhenUiUpdatesAreDelayed()
    {
        DownloadStatus? completedStatus = null;
        await RunAsync(item => completedStatus = item.Status);
        Assert.Null(completedStatus);

        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.Completed, completedStatus);
        Assert.Equal(100, _update.Progress);

        // Completion must release the subscription even though removal was deferred.
        _downloads.GetDownload(Harness.ProductId)!.Progress = 42;
        _dispatcher.Drain();
        Assert.Equal(100, _update.Progress);
    }

    [Theory]
    [InlineData(PackageJobStage.Resolve)]
    [InlineData(PackageJobStage.Download)]
    public async Task UnexpectedFailure_HasErrorWhenFailedStatusIsObserved(PackageJobStage stage)
    {
        var error = new IOException("disk unavailable");
        if (stage == PackageJobStage.Resolve)
            _h.Resolver.Throw = error;
        else
            _h.Downloader.Throw = error;

        // Like AppPage, observe the item's terminal status rather than the later callback.
        var download = _downloads.GetDownload(Harness.ProductId)!;
        Exception? errorWhenFailed = null;
        download.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DownloadItem.Status) && download.Status == DownloadStatus.Failed)
                errorWhenFailed = download.LastInstallError;
        };

        DownloadStatus? completedStatus = null;
        await RunAsync(item => completedStatus = item.Status);
        _dispatcher.Drain();

        Assert.Equal("disk unavailable", errorWhenFailed?.Message);
        Assert.Equal(DownloadStatus.Failed, completedStatus);
    }

    [Theory]
    [InlineData(PackageJobStage.Resolve)]
    [InlineData(PackageJobStage.Download)]
    public void AppPageOwnedFailure_LeavesUnexpectedErrorHandlingToThePage(PackageJobStage stage)
    {
        var download = _downloads.GetDownload(Harness.ProductId)!;
        var reporter = new DownloadItemJobReporter(_downloads, download, _dispatcher);

        reporter.Finished(new PackageJobResult(
            PackageJobOutcome.Failed, stage, Error: new IOException("disk unavailable"), Unexpected: true));
        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.Failed, download.Status);
        Assert.Null(download.LastInstallError);
    }

    [Theory]
    [InlineData(PackageDownloadOutcome.Cancelled, DownloadStatus.Cancelled)]
    [InlineData(PackageDownloadOutcome.Failed, DownloadStatus.Failed)]
    public async Task UnsuccessfulDownload_PreservesTheTerminalOutcome(
        PackageDownloadOutcome outcome, DownloadStatus expected)
    {
        _h.Downloader.Outcome = outcome;
        DownloadStatus? completedStatus = null;

        await RunAsync(item => completedStatus = item.Status);
        _dispatcher.Drain();

        Assert.Equal(expected, completedStatus);
    }

    [Fact]
    public async Task UpdateThatCompletesAfterItsRecordWasRemoved_IsStillReportedAsCompleted()
    {
        // Removing the record cancels the job's token, but the install can still finish.
        _h.Installer.OnInstall = () =>
            _dispatcher.Execute(() => _downloads.RemoveDownload(Harness.ProductId));
        DownloadStatus? completedStatus = null;

        await RunAsync(item => completedStatus = item.Status);
        _dispatcher.Drain();

        Assert.Null(_downloads.GetDownload(Harness.ProductId));
        Assert.Equal(DownloadStatus.Completed, completedStatus);
    }

    [Fact]
    public async Task OneItemFaults_ThatItemFails_AndTheRestOfTheBatchCompletes()
    {
        const string otherId = "9NOTHER";
        var other = new UpdateItem(TestLocalizer.Instance){ ProductId = otherId, Title = "Fabrikam App" };
        _h.Records.Add(otherId, "Fabrikam App", InstallerType.Packaged, "Fabrikam.App_8wekyb3d8bbwe");
        AddDownload(otherId, "Fabrikam App");
        _h.Resolver.ThrowForProduct = Harness.ProductId;

        var completed = new ConcurrentDictionary<string, DownloadStatus?>();
        await RunAsync(item => completed[item.ProductId] = item.Status, [_update, other]);
        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.Failed, completed[Harness.ProductId]);
        Assert.Equal(DownloadStatus.Completed, completed[otherId]);
    }
}
