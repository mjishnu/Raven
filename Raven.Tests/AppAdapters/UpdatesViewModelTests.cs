using Microsoft.Extensions.Logging.Abstractions;
using Raven.Tests.Jobs;
using Raven.Models;
using Raven.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class UpdatesViewModelTests : IDisposable
{
    [Fact]
    public void SuccessfulRemoval_RecountsSelectionWhilePeerIsStillRunning()
    {
        _model.ApplyCheckResult(new([
            new("pfn", "fast", "Fast", null, "Publisher", "1.0.0.0", "2.0.0.0", null, false),
            new("peer", "blocked", "Blocked", null, "Publisher", "1.0.0.0", "2.0.0.0", null, false)], 0, 2));
        var fast = _model.AvailableUpdates[0];
        var peer = _model.AvailableUpdates[1];
        fast.IsSelected = peer.IsSelected = true;
        fast.Status = peer.Status = DownloadStatus.Pending;
        _model.IsUpdating = true;
        fast.Status = DownloadStatus.Completed;
        typeof(UpdatesViewModel).GetMethod("OnUpdateItemCompleted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<Action<UpdateItem>>(_model)(fast);
        Assert.Same(peer, Assert.Single(_model.AvailableUpdates));
        Assert.Equal(0, _model.SelectedCount);
        Assert.False(_model.ButtonEnabled);
    }

    [Fact]
    public void RepeatedChecks_ReplacePendingRestartRows_AndKeepSessionCompletions()
    {
        var completed = new UpdateItem(TestLocalizer.Instance) { ProductId = "pending", Status = DownloadStatus.Completed };
        var unrelated = new UpdateItem(TestLocalizer.Instance) { ProductId = "other", Status = DownloadStatus.PendingRestart };
        _model.CompletedUpdates.Add(completed);
        _model.CompletedUpdates.Add(unrelated);
        var result = new UpdateCheckResult([new("pfn", "pending", "Pending", null, "Publisher",
            "1.0.0.0", "2.0.0.0", null, false, IsRegistrationPending: true)], 0, 1);

        _model.ApplyCheckResult(result);
        _model.ApplyCheckResult(result with { Updates = [result.Updates[0] with { ProductId = "PENDING", StoreVersion = "3.0.0.0" }] });

        Assert.Contains(completed, _model.CompletedUpdates);
        Assert.Contains(unrelated, _model.CompletedUpdates);
        var pending = Assert.Single(_model.CompletedUpdates, x =>
            x.ProductId.Equals("pending", StringComparison.OrdinalIgnoreCase) && x.Status == DownloadStatus.PendingRestart);
        Assert.Equal("3.0.0.0", pending.StoreVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstalledQueryFailure_IsError_WhileUserCancellationIsNot(bool cancel)
    {
        var installed = new FailingInstalledPackages();
        var detector = new UpdateDetector(new Raven.Tests.Updates.FakeVersionLookup(),
            new Raven.Tests.Updates.FixedArchitecture("x64"), new Raven.Tests.Updates.FakeRegistrationState());
        var model = new UpdatesViewModel(null!, new TestLocale(),
            new UpdateChecker(detector, installed, NullLogger<UpdateChecker>.Instance), null!,
            _downloads, _dispatcher, NullLogger<UpdatesViewModel>.Instance, TestLocalizer.Instance);
        if (cancel)
            installed.OnQuery = () => model.CancelCheckCommand.Execute(null);
        await model.CheckForUpdatesCommand.ExecuteAsync(null);
        _dispatcher.Drain();
        Assert.Equal(!cancel, model.CheckError is not null);
        Assert.Equal(cancel, model.ShowEmptyState);
        Assert.False(model.ShowCheckWarning);
    }

    private sealed class FailingInstalledPackages : Raven.Core.Packages.IInstalledPackages
    {
        public Action? OnQuery { get; set; }
        public Task<IReadOnlyList<Raven.Core.Packages.InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default)
        {
            OnQuery?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Installed apps query failed");
        }
        public Task<Raven.Core.Packages.InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(1, 3, true, false)]
    [InlineData(3, 3, false, true)]
    [InlineData(0, 3, false, false)]
    public void CheckCounts_ShowWarningOrError_InsteadOfFalseEmptyState(
        int failed, int total, bool warning, bool error)
    {
        _model.ApplyCheckResult(new([], failed, total));
        Assert.Equal(warning, _model.ShowCheckWarning);
        Assert.Equal(error, _model.CheckError is not null);
        Assert.Equal(failed == 0, _model.ShowEmptyState);
    }

    [Fact]
    public void PartialCheck_KeepsFoundUpdatesAlongsideWarning()
    {
        _model.ApplyCheckResult(new([new("pfn", "found", "Found", null, "Publisher",
            "1.0.0.0", "2.0.0.0", null, false)], 1, 2));
        Assert.Equal("found", Assert.Single(_model.AvailableUpdates).ProductId);
        Assert.True(_model.ShowCheckWarning);
        Assert.False(_model.CheckError is not null);
        Assert.False(_model.ShowEmptyState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllFailedCheck_ShowsWhetherItWasOffline(bool offline)
    {
        _model.ApplyCheckResult(new([], 2, 2, offline ? new HttpRequestException("No such host") : null));
        Assert.Equal(offline, _model.CheckError?.IsOffline);
    }

    [Fact]
    public void AllFailedCheck_ShowsErrorWithoutOverlappingEarlierCompletions()
    {
        var completed = new UpdateItem(TestLocalizer.Instance) { ProductId = "done", Status = DownloadStatus.Completed };
        _model.CompletedUpdates.Add(completed);
        _model.ApplyCheckResult(new([], 2, 2));
        Assert.True(_model.CheckError is not null);
        Assert.False(_model.ShowUpdatesList);
        Assert.Contains(completed, _model.CompletedUpdates);
    }

    private readonly TestUiDispatcher _dispatcher = new();
    private readonly DownloadManagerService _downloads;
    private readonly UpdatesViewModel _model;

    public UpdatesViewModelTests()
    {
        var item = new DownloadItem(TestLocalizer.Instance){
            ProductId = "a",
            Title = "Contoso",
            Status = DownloadStatus.Downloading,
            IsFromUpdateFlow = true,
        };
        _downloads = new(_dispatcher, new MemoryDownloadListStore(item), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        _model = CreateModel(_downloads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoredFailure_AppearsOnlyWhenItCameFromBulkUpdates(bool isFromUpdateFlow)
    {
        var failed = new DownloadItem(TestLocalizer.Instance)
        {
            ProductId = "failed-update", Status = DownloadStatus.Failed,
            IsFromUpdateFlow = isFromUpdateFlow, LastInstallError = new IOException("Update failed"),
        };
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(failed),
            MemoryDownloadListStore.DownloaderOptions, NullLogger<DownloadManagerService>.Instance,
            TimeProvider.System, TestLocalizer.Instance);

        var model = CreateModel(downloads);

        if (isFromUpdateFlow)
            Assert.Same(downloads.GetDownload("failed-update"), Assert.Single(model.FailedUpdates));
        else
            Assert.Empty(model.FailedUpdates);
        Assert.Equal(!isFromUpdateFlow, model.ShowEmptyState);
    }

    [Fact]
    public void GroupedRows_FollowAddsMovesRemovalsAndReset_WithoutCopyingJobs()
    {
        var first = new UpdateItem(TestLocalizer.Instance) { ProductId = "first" };
        var second = new UpdateItem(TestLocalizer.Instance) { ProductId = "second" };
        _model.AvailableUpdates.Add(first);
        _model.AvailableUpdates.Add(second);
        _model.AvailableUpdates.Move(1, 0);
        Assert.Equal([second, first], _model.Sections.SelectMany(x => x)
            .Where(x => x.IsSelectable).Select(x => x.Item));
        _model.AvailableUpdates.Remove(first);
        Assert.Same(second, Assert.Single(_model.Sections.SelectMany(x => x)).Item);

        _model.AvailableUpdates.Clear();
        var completed = new UpdateItem(TestLocalizer.Instance) { Status = DownloadStatus.Completed };
        _model.CompletedUpdates.Add(completed);
        var failed = _downloads.GetDownload("a")!;
        _model.FailedUpdates.Add(failed);
        var rows = _model.Sections.SelectMany(x => x).ToArray();
        Assert.Same(completed, Assert.Single(rows, x => x.Item is not null).Item);
        Assert.Same(failed, Assert.Single(rows, x => x.Failure is not null).Failure);
        Assert.All(rows, row => Assert.False(row.IsSelectable));
        _model.CompletedUpdates.Clear();
        _model.FailedUpdates.Clear();
        Assert.Empty(_model.Sections.SelectMany(x => x));
    }

    [Fact]
    public void GroupedRows_CheckingHidesRows_ThenRestoresTheirLiveModels()
    {
        var item = new UpdateItem(TestLocalizer.Instance) { ProductId = "original" };
        _model.AvailableUpdates.Add(item);
        Assert.Same(item, Assert.Single(_model.Sections.SelectMany(x => x)).Item);
        _model.IsChecking = true;
        Assert.Empty(_model.Sections.SelectMany(x => x));
        Assert.Same(item, Assert.Single(_model.AvailableUpdates));
        _model.IsChecking = false;
        Assert.Same(item, Assert.Single(_model.Sections.SelectMany(x => x)).Item);
    }

    // Without a batch service only the download subscriptions and cancel logic are exercised.
    private UpdatesViewModel CreateModel(DownloadManagerService downloads, BatchUpdateService? batch = null) =>
        new(null!, new TestLocale(), null!, batch!, downloads, _dispatcher, NullLogger<UpdatesViewModel>.Instance, TestLocalizer.Instance);

    private static ProductData Product(string id, string title) => new()
    {
        ProductId = id,
        Title = title,
        Description = "",
        PublisherName = "",
        Logo = new Image("", "Transparent", 0, 0),
        Screenshots = [],
        Rating = 0,
        RatingCount = 0,
        InstallerType = InstallerType.Packaged,
    };

    public void Dispose() => _downloads.Dispose();

    [Fact]
    public void FailureReordering_KeepsTheErrorBanner()
    {
        var item = _downloads.GetDownload("a")!;
        // The load resets interrupted jobs. Reactivate it before adding an inactive row,
        // ensuring Failed moves it behind the other row's active slot.
        _downloads.SetStatus(item, DownloadStatus.Downloading);
        _dispatcher.Drain();
        _downloads.AddDownload(Product("b", "Other"));
        _dispatcher.Drain();

        _downloads.SetLastError("a", new IOException("Install failed"));
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();

        Assert.Same(item, Assert.Single(_model.FailedUpdates));

        // Still subscribed after the move: clearing the error clears the banner.
        _downloads.SetLastError("a", null);
        _dispatcher.Drain();
        Assert.Empty(_model.FailedUpdates);
    }

    [Fact]
    public void ResetAfterReordering_DetachesTheRemovedItems()
    {
        var item = _downloads.GetDownload("a")!;
        _downloads.SetStatus(item, DownloadStatus.Downloading);
        _downloads.AddDownload(Product("b", "Other"));
        _downloads.SetStatus(item, DownloadStatus.Completed);
        _dispatcher.Drain();

        _dispatcher.Execute(() => _ = _downloads.ResetAllDownloadsAsync());
        item.LastInstallError = new IOException("Late failure");
        _dispatcher.Drain();

        Assert.Empty(_model.FailedUpdates);
    }

    [Theory]
    [InlineData(DownloadStatus.Completed)]
    [InlineData(DownloadStatus.Failed)]
    public void CancellingAQueuedUpdate_CancelsItsClaim(DownloadStatus earlier)
    {
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(
            new DownloadItem(TestLocalizer.Instance){ ProductId = "c", Title = "Fabrikam", Status = earlier }), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        var model = CreateModel(downloads);
        var queued = new UpdateItem(TestLocalizer.Instance){ ProductId = "c", Title = "Fabrikam", Status = DownloadStatus.Pending };
        model.AvailableUpdates.Add(queued);

        using var cts = new CancellationTokenSource();
        downloads.TryBeginJob(new("c", InstallerType.Packaged, Market.US, Lang.en), cts, isFromUpdateFlow: true);
        _dispatcher.Drain();
        _dispatcher.Execute(() => model.CancelUpdateCommand.Execute("c"));

        Assert.Equal(DownloadStatus.Cancelling, downloads.GetDownload("c")!.Status);
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task UpdateButton_StaysAvailableWhileABatchRuns_SoMoreAppsCanJoinIt()
    {
        using var h = new Harness();
        using var resolving = new ManualResetEventSlim();
        h.Resolver.OnResolve = () => resolving.Wait(TestContext.Current.CancellationToken);
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        var model = CreateModel(downloads, new BatchUpdateService(h.Runner, downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, new JobSlots()));
        model.AvailableUpdates.Add(new UpdateItem(TestLocalizer.Instance){ ProductId = Harness.ProductId, Title = "Contoso App", IsSelected = true });
        model.SelectedCount = 1;

        var batch = model.CheckForUpdatesOrUpdateCommand.ExecuteAsync(null);
        try
        {
            Assert.False(batch.IsCompleted);
            Assert.True(model.CheckForUpdatesOrUpdateCommand.CanExecute(null));
        }
        finally
        {
            resolving.Set();
            await batch;
        }
    }

    [Fact]
    public async Task Update_SkipsAnAppWhoseInstallIsAlreadyRunning()
    {
        using var h = new Harness();
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        downloads.AddDownload(Product(Harness.ProductId, "Contoso App")); // active, like an app page job
        _dispatcher.Drain();
        var model = CreateModel(downloads, new BatchUpdateService(h.Runner, downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, new JobSlots()));
        var row = new UpdateItem(TestLocalizer.Instance){ ProductId = Harness.ProductId, Title = "Contoso App", IsSelected = true };
        model.AvailableUpdates.Add(row);
        model.SelectedCount = 1;

        await model.CheckForUpdatesOrUpdateCommand.ExecuteAsync(null);

        Assert.False(h.Resolver.WasCalled);
        Assert.Null(row.Status);
    }
}
