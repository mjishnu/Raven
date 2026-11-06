using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;
using Raven.Tests.AppAdapters;

namespace Raven.Tests.Persistence;

public sealed class DownloadRecoveryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "raven-download-recovery-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_directory, "Downloads.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private async Task WriteJsonAsync(string json)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, json, TestContext.Current.CancellationToken);
    }

    private PersistentListStore<DownloadRecord> CreateStore() => new(FilePath, DownloadRecord.JsonTypeInfo);

    private DownloadManagerService CreateManager() => new(
        new TestUiDispatcher(), CreateStore(), MemoryDownloadListStore.DownloaderOptions,
        NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

    [Fact]
    public async Task OmittedFields_KeepTheirDefaultsAndAllowTheRecoveredListToBeSaved()
    {
        await WriteJsonAsync("""[{"ProductId":"minimal"}]""");
        var beforeLoad = DateTime.UtcNow;
        using var downloads = CreateManager();

        await downloads.InitializeAsync();

        var item = Assert.Single(downloads.Downloads);
        Assert.Equal("minimal", item.ProductId);
        Assert.Equal(string.Empty, item.Title);
        Assert.Equal(string.Empty, item.PublisherName);
        Assert.Empty(item.DownloadedFiles);
        Assert.InRange(item.LastAccessedAt, beforeLoad, DateTime.UtcNow);
        Assert.Equal(DownloadStatus.Cancelled, item.Status);

        await downloads.FlushAsync();

        var saved = Assert.Single(await CreateStore().LoadAsync());
        Assert.Equal("minimal", saved.ProductId);
        Assert.Equal(string.Empty, saved.Title);
        Assert.Equal(string.Empty, saved.PublisherName);
        Assert.Empty(saved.DownloadedFiles);
        Assert.Equal(item.LastAccessedAt, saved.LastAccessedAt);
        Assert.Equal(DownloadStatus.Cancelled, saved.Status);
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task NullRows_AreSkippedWhileValidPeersAndTheNewestDuplicateCanBeSaved()
    {
        await WriteJsonAsync("""
            [
              {"ProductId":"duplicate","Title":"Older","LastAccessedAt":"2026-01-01T00:00:00Z","Status":7,"DownloadedFiles":[]},
              null,
              {"ProductId":"peer","Title":"Peer","LastAccessedAt":"2026-02-01T00:00:00Z","Status":7,"DownloadedFiles":[]},
              {},
              {"ProductId":"duplicate","Title":"Newest","LastAccessedAt":"2026-03-01T00:00:00Z","Status":7,"DownloadedFiles":[]}
            ]
            """);
        using var downloads = CreateManager();

        await downloads.InitializeAsync();

        Assert.Equal(["Newest", "Peer"], downloads.Downloads.Select(item => item.Title));
        Assert.Equal("Newest", downloads.GetDownload("duplicate")!.Title);

        await downloads.FlushAsync();

        var saved = await CreateStore().LoadAsync();
        Assert.Equal(["duplicate", "peer"], saved.Select(record => record.ProductId));
        Assert.Equal(["Newest", "Peer"], saved.Select(record => record.Title));
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task NullFileCollection_BecomesAnEmptyCollectionAndDoesNotBlockSavingPeers()
    {
        await WriteJsonAsync("""
            [
              {"ProductId":"empty","Status":7,"DownloadedFiles":null},
              {"ProductId":"peer","Status":7,"DownloadedFiles":[]}
            ]
            """);
        using var downloads = CreateManager();

        await downloads.InitializeAsync();

        Assert.Equal(2, downloads.Downloads.Count);
        Assert.Empty(downloads.GetDownload("empty")!.DownloadedFiles);
        Assert.NotNull(downloads.GetDownload("peer"));

        await downloads.FlushAsync();

        var saved = await CreateStore().LoadAsync();
        Assert.Equal(2, saved.Count);
        Assert.Empty(saved.Single(record => record.ProductId == "empty").DownloadedFiles);
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task NullFiles_AreSkippedWhileVerifiedFileDetailsSurviveSaving()
    {
        await WriteJsonAsync("""
            [{
              "ProductId":"files", "Status":7,
              "DownloadedFiles":[null,{"Path":"package.msix","Hash":"verified","IsMainPackage":true},null]
            }]
            """);
        using var downloads = CreateManager();

        await downloads.InitializeAsync();

        var item = Assert.Single(downloads.Downloads);
        var file = Assert.Single(item.DownloadedFiles);
        Assert.Equal("package.msix", file.Path);
        Assert.Equal("verified", file.Hash);
        Assert.True(file.IsMainPackage);

        await downloads.FlushAsync();

        var saved = Assert.Single(await CreateStore().LoadAsync());
        var savedFile = Assert.Single(saved.DownloadedFiles);
        Assert.Equal("package.msix", savedFile.Path);
        Assert.Equal("verified", savedFile.Hash);
        Assert.True(savedFile.IsMainPackage);
        Assert.False(File.Exists(FilePath + ".corrupted"));
    }

    [Fact]
    public async Task RecoveredBulkUpdateOrigin_SurvivesManagerFlushAndRestart()
    {
        await WriteJsonAsync("""
            [{"ProductId":"bulk-update","Status":4,"IsFromUpdateFlow":true}]
            """);
        using (var downloads = CreateManager())
        {
            await downloads.InitializeAsync();
            Assert.True(Assert.Single(downloads.Downloads).IsFromUpdateFlow);
            await downloads.FlushAsync();
        }

        using var restarted = CreateManager();
        await restarted.InitializeAsync();

        var restored = Assert.Single(restarted.Downloads);
        Assert.Equal("bulk-update", restored.ProductId);
        Assert.True(restored.IsFromUpdateFlow);
        Assert.Equal(DownloadStatus.Failed, restored.Status);
    }
}
