using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Raven.Core.Jobs;
using Raven.Core.Tests.Jobs;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.Core.Tests.AppAdapters;

public sealed class BatchUpdateServiceTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly DispatcherQueue _dispatcher = new();
    private readonly DownloadManagerService _downloads;
    private readonly UpdateItem _update = new() { ProductId = Harness.ProductId, Title = "Contoso App" };

    public BatchUpdateServiceTests()
    {
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions);
        AddDownload(Harness.ProductId, "Contoso App");
    }

    public void Dispose() => _h.Dispose();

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
            NullLogger<BatchUpdateService>.Instance
        ).UpdateAppsAsync(items ?? [_update], _dispatcher, TestContext.Current.CancellationToken, onCompleted, Market.US, Lang.en);

    [Fact]
    public void NewItem_ReceivesItsFirstAndTerminalStatus_BeforeQueuedInsertionIsVisible()
    {
        var dispatcher = new DispatcherQueue();
        var downloads = new DownloadManagerService(dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions);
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
        Assert.Null(item.StatusTextOverride);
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
            _dispatcher.Execute(() => _downloads.RemoveDownload(Harness.ProductId, deleteFiles: false));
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
        var other = new UpdateItem { ProductId = otherId, Title = "Fabrikam App" };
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
