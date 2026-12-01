using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Jobs;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class DownloadManagerActivityTests : IDisposable
{
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly DownloadManagerService _downloads;

    public DownloadManagerActivityTests() =>
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

    public void Dispose() => _downloads.Dispose();

    private static PackageJobRequest Request(string productId) =>
        new(productId, InstallerType.Packaged, Market.US, Lang.en, Title: productId);

    [Fact]
    public void ActiveJobCount_TracksClaimsOnly()
    {
        using var cts = new CancellationTokenSource();
        Assert.Equal(0, _downloads.ActiveJobCount);

        Assert.NotNull(_downloads.TryBeginJob(Request("one"), cts));
        Assert.Equal(1, _downloads.ActiveJobCount);

        using (_downloads.TryBeginLocalInstall())
            Assert.Equal(1, _downloads.ActiveJobCount);

        _downloads.EndJob("one", cts);
        Assert.Equal(0, _downloads.ActiveJobCount);
    }

    [Fact]
    public void ActiveJobsChanged_RaisedOnBeginAndEnd()
    {
        var counts = new List<int>();
        _downloads.ActiveJobsChanged += (_, _) => counts.Add(_downloads.ActiveJobCount);
        using var cts = new CancellationTokenSource();
        using var stranger = new CancellationTokenSource();

        _downloads.TryBeginJob(Request("one"), cts);
        Assert.Null(_downloads.TryBeginJob(Request("one"), stranger));
        _downloads.EndJob("one", stranger);
        _downloads.TryBeginLocalInstall()!.Dispose();
        _downloads.EndJob("one", cts);

        Assert.Equal([1, 0], counts);
    }

    [Fact]
    public void CancelAll_CancelsEveryClaimToken()
    {
        using var one = new CancellationTokenSource();
        using var two = new CancellationTokenSource();
        _downloads.TryBeginJob(Request("one"), one);
        _downloads.TryBeginJob(Request("two"), two);

        _downloads.CancelAll();
        _dispatcher.Drain();

        Assert.True(one.IsCancellationRequested);
        Assert.True(two.IsCancellationRequested);
    }

    [Fact]
    public async Task MarkResuming_SetsPendingWithoutTouchingOthers()
    {
        var store = new MemoryDownloadListStore(
            Item("cut", DownloadStatus.Downloading),
            Item("done", DownloadStatus.Completed),
            Item("other", DownloadStatus.Installing),
            Item("failed", DownloadStatus.Failed));
        var saves = 0;
        store.OnSave = _ => saves++;
        using var downloads = new DownloadManagerService(_dispatcher, store, MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        await downloads.InitializeAsync();

        _dispatcher.Execute(() => downloads.MarkResuming(["cut", "failed", "missing"]));
        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.Pending, downloads.GetDownload("cut")!.Status);
        Assert.Equal(DownloadStatus.Pending, downloads.GetDownload("failed")!.Status);
        Assert.Equal(DownloadStatus.Completed, downloads.GetDownload("done")!.Status);
        // Loaded as cancelled: the headless owner's job ended with its process.
        Assert.Equal(DownloadStatus.Cancelled, downloads.GetDownload("other")!.Status);
        Assert.Null(downloads.GetDownload("missing"));
        Assert.Equal(["cut", "failed"], downloads.Downloads.Take(2).Select(item => item.ProductId).Order());
        Assert.Equal(0, saves);
    }

    private static DownloadItem Item(string productId, DownloadStatus status) =>
        new(TestLocalizer.Instance) { ProductId = productId, Title = productId, Status = status, LastAccessedAt = DateTime.UtcNow };
}
