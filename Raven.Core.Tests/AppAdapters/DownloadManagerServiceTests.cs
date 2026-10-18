using Microsoft.UI.Dispatching;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.Core.Tests.AppAdapters;

internal sealed class MemoryDownloadListStore(params DownloadItem[] seed) : IPersistentListStore<DownloadItem>
{
    public Action<List<DownloadItem>>? OnSave { get; set; }
    public Task<List<DownloadItem>> LoadAsync() => Task.FromResult(seed.ToList());
    public Task SaveAsync(List<DownloadItem> items)
    {
        OnSave?.Invoke(items);
        return Task.CompletedTask;
    }
}

public sealed class DownloadManagerServiceTests
{
    private readonly DispatcherQueue _dispatcher = new();
    private readonly MemoryDownloadListStore _store = new();
    private readonly DownloadManagerService _downloads;

    public DownloadManagerServiceTests() => _downloads = new(_dispatcher, _store);

    private static ProductData Product(string id, string title = "Contoso") => new()
    {
        ProductId = id,
        Title = title,
        Description = string.Empty,
        PublisherName = string.Empty,
        Logo = new Image(string.Empty, "Transparent", 0, 0),
        Screenshots = [],
        Rating = 0,
        RatingCount = 0,
        InstallerType = InstallerType.Packaged,
    };

    [Fact]
    public void RemovalBeforeQueuedInsertion_DoesNotResurrectTheRow()
    {
        _downloads.AddDownload(Product("a"));
        _dispatcher.Execute(() => _downloads.RemoveDownload("a", deleteFiles: false));

        _dispatcher.Drain();

        Assert.Empty(_downloads.Downloads);
        Assert.Null(_downloads.GetRecord("a"));
    }

    [Fact]
    public void ResetBeforeQueuedInsertion_CancelsTheRegisteredJob()
    {
        _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.RegisterCancellationToken("a", cts);

        _dispatcher.Execute(() => _downloads.ResetAllDownloads(deleteFiles: false));
        _dispatcher.Drain();

        Assert.True(cts.IsCancellationRequested);
        Assert.Empty(_downloads.Downloads);
    }

    [Fact]
    public void ResetBeforeTokenRegistration_RemembersTheCancellation()
    {
        _downloads.AddDownload(Product("a"));
        _dispatcher.Execute(() => _downloads.ResetAllDownloads(deleteFiles: false));
        using var cts = new CancellationTokenSource();

        _downloads.RegisterCancellationToken("a", cts);

        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void CancellationThatFinishesSynchronously_KeepsItsTerminalStatus()
    {
        var item = _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.RegisterCancellationToken("a", cts);
        using var registration = cts.Token.Register(() => _downloads.SetStatus(item, DownloadStatus.Cancelled));
        _dispatcher.Drain();

        _dispatcher.Execute(() => _downloads.CancelDownload("a"));

        Assert.Equal(DownloadStatus.Cancelled, item.Status);
        Assert.Null(item.StatusTextOverride);
    }

    [Theory]
    [InlineData(DownloadStatus.Installing, true)]
    [InlineData(DownloadStatus.Completed, false)]
    public void CancelDuringInstall_LeavesTheOutcomeToTheRunner(DownloadStatus status, bool cancelled)
    {
        var item = _downloads.AddDownload(Product("a"));
        _downloads.SetStatus(item, status);
        using var cts = new CancellationTokenSource();
        _downloads.RegisterCancellationToken("a", cts);
        _dispatcher.Drain();

        _dispatcher.Execute(() => _downloads.CancelDownload("a"));

        Assert.Equal(status, item.Status);
        Assert.Equal(cancelled, cts.IsCancellationRequested);
    }

    [Fact]
    public void RecordedFiles_AreReadableBeforeQueuedInsertion()
    {
        _downloads.AddDownload(Product("a"));

        _downloads.AddDownloadedFile("a", "package.msix", "verified", isMainPackage: true);
        _downloads.AddDownloadedFile("a", "package.msix", null, isMainPackage: true);

        var file = Assert.Single(_downloads.GetRecord("a")!.Files);
        Assert.Equal("verified", file.Hash);
        Assert.True(file.IsMainPackage);
    }

    [Fact]
    public void StatusChanges_MaintainAlphabeticalActiveAndRecentInactiveSections()
    {
        var z = _downloads.AddDownload(Product("z", "Zulu"));
        var a = _downloads.AddDownload(Product("a", "Alpha"));
        var m = _downloads.AddDownload(Product("m", "Mike"));
        _dispatcher.Drain();
        Assert.Equal(["a", "m", "z"], _downloads.Downloads.Select(x => x.ProductId));

        _downloads.SetStatus(a, DownloadStatus.Completed);
        _downloads.SetStatus(z, DownloadStatus.Cancelled);
        _dispatcher.Drain();
        Assert.Equal(["m", "z", "a"], _downloads.Downloads.Select(x => x.ProductId));

        _downloads.SetStatus(a, DownloadStatus.Pending);
        _dispatcher.Drain();
        Assert.Equal(["a", "m", "z"], _downloads.Downloads.Select(x => x.ProductId));
    }

    [Theory]
    [InlineData(DownloadStatus.Pending)]
    [InlineData(DownloadStatus.Downloading)]
    [InlineData(DownloadStatus.Installing)]
    [InlineData(DownloadStatus.Cancelling)]
    public void Restart_LoadsInterruptedWorkAsCancelled(DownloadStatus status)
    {
        var store = new MemoryDownloadListStore(new DownloadItem
        {
            ProductId = "a",
            Status = status,
            DownloadedFiles = [new() { Path = "recorded.msix" }],
        });
        var downloads = new DownloadManagerService(_dispatcher, store);

        Assert.Equal(DownloadStatus.Cancelled, Assert.Single(downloads.Downloads).Status);
    }

    [Fact]
    public async Task StatusChange_IsSavedOnlyOnceApplied()
    {
        var ct = TestContext.Current.CancellationToken;
        var saves = new SemaphoreSlim(0);
        DownloadStatus? lastSaved = null;
        _store.OnSave = items =>
        {
            lastSaved = items.Single(x => x.ProductId == "a").Status;
            saves.Release();
        };
        var item = _downloads.AddDownload(Product("a"));
        _dispatcher.Drain();
        Assert.True(await saves.WaitAsync(TimeSpan.FromSeconds(5), ct)); // the new row's save

        _downloads.SetStatus(item, DownloadStatus.Cancelled);
        Assert.False(await saves.WaitAsync(TimeSpan.FromMilliseconds(300), ct)); // still queued for the UI thread

        _dispatcher.Drain();
        Assert.True(await saves.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(DownloadStatus.Cancelled, lastSaved);
    }

    [Fact]
    public void Load_KeepsTheMostRecentRecordOfADuplicatedProduct_AndTheRecordsAfterIt()
    {
        var store = new MemoryDownloadListStore(
            new DownloadItem { ProductId = "a", Title = "Old", LastAccessedAt = new DateTime(2026, 1, 1) },
            new DownloadItem { ProductId = "a", Title = "New", LastAccessedAt = new DateTime(2026, 2, 1) },
            new DownloadItem { ProductId = "b", Title = "Other", LastAccessedAt = new DateTime(2025, 1, 1) });

        var downloads = new DownloadManagerService(_dispatcher, store);

        Assert.Equal(["New", "Other"], downloads.Downloads.Select(x => x.Title));
        Assert.Equal("New", downloads.GetDownload("a")!.Title);
    }

    [Theory]
    [InlineData(DownloadStatus.Completed)]
    [InlineData(DownloadStatus.Failed)]
    public void RequestedCancellation_LeavesTheEarlierRecord_AndCancelsTheJobWhenItRegisters(DownloadStatus earlier)
    {
        var item = _downloads.AddDownload(Product("a"));
        _downloads.SetStatus(item, earlier);
        _dispatcher.Drain();

        _downloads.RequestCancellation("a");
        using var cts = new CancellationTokenSource();
        _downloads.RegisterCancellationToken("a", cts);

        Assert.Equal(earlier, item.Status);
        Assert.True(cts.IsCancellationRequested);
    }
}
