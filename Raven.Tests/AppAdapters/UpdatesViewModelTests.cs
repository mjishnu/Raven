using Microsoft.Extensions.Logging.Abstractions;
using Raven.Tests.Jobs;
using Raven.Models;
using Raven.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class UpdatesViewModelTests : IDisposable
{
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
        _downloads.GetDownload("a")!.IsFromUpdateFlow = true;
        _model = CreateModel(_downloads);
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

        _dispatcher.Execute(() => _downloads.ResetAllDownloads(deleteFiles: false));
        item.LastInstallError = new IOException("Late failure");
        _dispatcher.Drain();

        Assert.Empty(_model.FailedUpdates);
    }

    [Theory]
    [InlineData(DownloadStatus.Completed)]
    [InlineData(DownloadStatus.Failed)]
    public void CancellingAQueuedUpdate_KeepsTheEarlierRecord_AndCancelsTheJobWhenItStarts(DownloadStatus earlier)
    {
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(
            new DownloadItem(TestLocalizer.Instance){ ProductId = "c", Title = "Fabrikam", Status = earlier }), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        var model = CreateModel(downloads);
        var queued = new UpdateItem(TestLocalizer.Instance){ ProductId = "c", Title = "Fabrikam", Status = DownloadStatus.Pending };
        model.AvailableUpdates.Add(queued);

        _dispatcher.Execute(() => model.CancelUpdateCommand.Execute("c"));
        using var cts = new CancellationTokenSource();
        downloads.RegisterCancellationToken("c", cts);

        Assert.Equal(DownloadStatus.Cancelling, queued.Status);
        Assert.Equal(earlier, downloads.GetDownload("c")!.Status);
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task UpdateButton_StaysAvailableWhileABatchRuns_SoMoreAppsCanJoinIt()
    {
        using var h = new Harness();
        using var resolving = new ManualResetEventSlim();
        h.Resolver.OnResolve = () => resolving.Wait(TestContext.Current.CancellationToken);
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        var model = CreateModel(downloads, new BatchUpdateService(h.Runner, downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, new UpdateSessionLock(new Raven.Core.Platform.RavenPaths(h.WorkDir, h.WorkDir), TimeProvider.System)));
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
        var model = CreateModel(downloads, new BatchUpdateService(h.Runner, downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, new UpdateSessionLock(new Raven.Core.Platform.RavenPaths(h.WorkDir, h.WorkDir), TimeProvider.System)));
        var row = new UpdateItem(TestLocalizer.Instance){ ProductId = Harness.ProductId, Title = "Contoso App", IsSelected = true };
        model.AvailableUpdates.Add(row);
        model.SelectedCount = 1;

        await model.CheckForUpdatesOrUpdateCommand.ExecuteAsync(null);

        Assert.False(h.Resolver.WasCalled);
        Assert.Null(row.Status);
    }
}
