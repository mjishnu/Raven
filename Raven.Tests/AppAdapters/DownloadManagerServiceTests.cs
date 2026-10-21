using Microsoft.Extensions.Options;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

internal sealed class MemoryDownloadListStore(params DownloadItem[] seed) : IPersistentListStore<DownloadRecord>
{
    public Func<List<DownloadRecord>, Task>? SaveOverride { get; set; }
    public Exception? LoadError { get; set; }

    /// <summary>A downloads root no test creates; tests that delete files pass deleteFiles: false.</summary>
    public static IOptions<PackageDownloaderOptions> DownloaderOptions { get; } = Options.Create(
        new PackageDownloaderOptions { DownloadsRoot = Path.Combine(Path.GetTempPath(), "raven-tests-no-downloads") });

    public Action<List<DownloadRecord>>? OnSave { get; set; }
    public Task<List<DownloadRecord>> LoadAsync() =>
        LoadError is null ? Task.FromResult(seed.Select(x => x.ToRecord()).ToList()) : Task.FromException<List<DownloadRecord>>(LoadError);
    public Task SaveAsync(List<DownloadRecord> items)
    {
        OnSave?.Invoke(items);
        return SaveOverride?.Invoke(items) ?? Task.CompletedTask;
    }
}

public sealed class DownloadManagerServiceTests : IDisposable
{
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly MemoryDownloadListStore _store = new();
    private readonly DownloadManagerService _downloads;

    public DownloadManagerServiceTests() => _downloads = new(_dispatcher, _store, MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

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

    public void Dispose() => _downloads.Dispose();

    [Fact]
    public void SameTitleProducts_OwnSeparateFolders_AndRemoveKeepsTheOther()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-folder-tests-" + Guid.NewGuid().ToString("N"));
        var options = Options.Create(new PackageDownloaderOptions { DownloadsRoot = root });
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(), options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        try
        {
            var planner = new DownloadPlanner(downloads, options);
            var entry = new FileEntry("app.msix", "http://127.0.0.1:9/app", []);
            var first = planner.Plan(entry, downloads.EnsureRecord("ONE", "Same title", InstallerType.Packaged, null));
            var second = planner.Plan(entry, downloads.EnsureRecord("TWO", "Same title", InstallerType.Packaged, null));
            Assert.NotEqual(first.DownloadDirectory, second.DownloadDirectory);
            foreach (var plan in new[] { first, second })
            {
                Directory.CreateDirectory(plan.DownloadDirectory);
                File.WriteAllText(plan.MainPackagePath, "package");
            }
            _dispatcher.Drain();
            _dispatcher.Execute(() => downloads.RemoveDownload("ONE"));
            Assert.False(Directory.Exists(first.DownloadDirectory));
            Assert.Equal("package", File.ReadAllText(second.MainPackagePath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void DeferredResult_IsAPersistableInactivePendingRestart()
    {
        var item = _downloads.AddDownload(Product("pending"));
        var reporter = new DownloadItemJobReporter(_downloads, item, _dispatcher);
        reporter.Finished(new PackageJobResult(PackageJobOutcome.Completed, PackageJobStage.Install,
            InstallOutcome: InstallOutcome.RegistrationDeferred));
        _dispatcher.Drain();

        Assert.Equal(DownloadStatus.PendingRestart, item.Status);
        Assert.False(item.IsActive);
        Assert.Equal(DownloadStatus.PendingRestart, item.ToRecord().Status);
    }

    [Fact]
    public async Task FlushAsync_WaitsForTheSaveBeforeCompleting()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _downloads.AddDownload(Product("flush"));
        _dispatcher.Drain();
        _store.SaveOverride = _ => gate.Task;
        var flush = _downloads.FlushAsync();
        Assert.False(flush.IsCompleted);
        gate.SetResult();
        await flush;
    }

    [Fact]
    public async Task SaveSnapshot_DoesNotFollowLaterFileMutations()
    {
        var saved = new TaskCompletionSource<DownloadRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = _downloads.AddDownload(Product("snapshot"));
        _dispatcher.Drain();
        _downloads.FileVerified(item.ProductId, "one.msix", "first", true);
        _store.OnSave = items => saved.TrySetResult(items.Single(x => x.ProductId == item.ProductId));
        _dispatcher.Execute(() => _ = _downloads.FlushAsync());
        var snapshot = await saved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        _downloads.FileVerified(item.ProductId, "two.msix", "second", false);
        Assert.Single(snapshot.DownloadedFiles);
        _downloads.FileVerified(item.ProductId, "one.msix", "changed", true);
        Assert.Equal("first", snapshot.DownloadedFiles[0].Hash);
    }

    [Fact]
    public void ADownloadsFileThatFailedToLoad_IsNeverOverwritten()
    {
        var saves = 0;
        var store = new MemoryDownloadListStore { LoadError = new IOException("locked"), OnSave = _ => saves++ };
        using var downloads = new DownloadManagerService(_dispatcher, store, MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

        var item = downloads.AddDownload(Product("a"));
        _dispatcher.Drain();
        downloads.SetStatus(item, DownloadStatus.Completed);
        _dispatcher.Drain();
        _dispatcher.Execute(() => _ = downloads.FlushAsync());
        Thread.Sleep(200);

        Assert.Equal(0, saves);
    }

    [Fact]
    public void RemovalBeforeQueuedInsertion_DoesNotResurrectTheRow()
    {
        _downloads.AddDownload(Product("a"));
        _dispatcher.Execute(() => _downloads.RemoveDownload("a", deleteFiles: false));

        _dispatcher.Drain();

        Assert.Empty(_downloads.Downloads);
        Assert.Null(_downloads.GetDownload("a"));
    }

    [Fact]
    public void ResetBeforeQueuedInsertion_CancelsTheRegisteredJob()
    {
        _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts);

        _dispatcher.Execute(() => _downloads.ResetAllDownloads(deleteFiles: false));
        _dispatcher.Drain();

        Assert.True(cts.IsCancellationRequested);
        Assert.Empty(_downloads.Downloads);
    }

    [Fact]
    public void EndingAnEarlierJob_DoesNotReleaseTheNextJobsClaim()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        using var third = new CancellationTokenSource();
        var request = new PackageJobRequest("a", InstallerType.Packaged, Market.US, Lang.en);
        Assert.NotNull(_downloads.TryBeginJob(request, first));
        Assert.Null(_downloads.TryBeginJob(request, second));
        _downloads.EndJob("a", first);
        Assert.NotNull(_downloads.TryBeginJob(request, second));
        _downloads.EndJob("a", first);
        Assert.Null(_downloads.TryBeginJob(request, third));
        _dispatcher.Drain();
        _dispatcher.Execute(() => _downloads.CancelDownload("a"));
        Assert.True(second.IsCancellationRequested);
        Assert.False(first.IsCancellationRequested);
    }

    [Fact]
    public void CancellationThatFinishesSynchronously_KeepsItsTerminalStatus()
    {
        var item = _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts);
        using var registration = cts.Token.Register(() => _downloads.SetStatus(item, DownloadStatus.Cancelled));
        _dispatcher.Drain();

        _dispatcher.Execute(() => _downloads.CancelDownload("a"));

        Assert.Equal(DownloadStatus.Cancelled, item.Status);
        Assert.False(item.IsResolving);
    }

    [Theory]
    [InlineData(DownloadStatus.Installing, true)]
    [InlineData(DownloadStatus.Completed, false)]
    public void CancelDuringInstall_LeavesTheOutcomeToTheRunner(DownloadStatus status, bool cancelled)
    {
        var item = _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts);
        _downloads.SetStatus(item, status);
        if (status == DownloadStatus.Completed)
            _downloads.EndJob("a", cts);
        _dispatcher.Drain();

        _dispatcher.Execute(() => _downloads.CancelDownload("a"));

        Assert.Equal(status, item.Status);
        Assert.Equal(cancelled, cts.IsCancellationRequested);
    }

    [Fact]
    public void RecordedFiles_AreReadableBeforeQueuedInsertion()
    {
        _downloads.AddDownload(Product("a"));

        _downloads.FileVerified("a", "package.msix", "verified", isMainPackage: true);

        var file = Assert.Single(_downloads.EnsureRecord("a", "Contoso", InstallerType.Packaged, null).Files);
        Assert.Equal("verified", file.Hash);
        Assert.True(file.IsMainPackage);
        Assert.Equal("verified", _downloads.GetFileHash("a", "PACKAGE.msix"));
    }

    [Fact]
    public void EnsureRecord_CreatesAMissingRecord_AndKeepsAnExistingOne()
    {
        var existing = _downloads.AddDownload(Product("a", "Contoso"));

        _downloads.EnsureRecord("a", "Other title", InstallerType.Packaged, null);
        var created = _downloads.EnsureRecord("b", "Fabrikam", InstallerType.Unpackaged, "Fabrikam_8wekyb3d8bbwe");
        _dispatcher.Drain();

        Assert.Same(existing, _downloads.GetDownload("a"));
        Assert.Equal("Contoso", existing.Title);
        Assert.Equal(("Fabrikam", InstallerType.Unpackaged), (created.Title, created.InstallerType));
        Assert.Contains(_downloads.Downloads, d => d.ProductId == "b");
    }

    [Fact]
    public void DownloadStarted_DropsEntriesForOtherFiles_AndRecordsTheFolder()
    {
        _downloads.AddDownload(Product("a"));
        _downloads.FileVerified("a", @"C:\d\old.appx", "h1", isMainPackage: false);
        _downloads.FileVerified("a", @"C:\d\main.msix", "h2", isMainPackage: true);

        _downloads.DownloadStarted("a", @"C:\d", new HashSet<string>([@"C:\d\main.msix"], StringComparer.OrdinalIgnoreCase));
        _dispatcher.Drain();

        Assert.Equal([@"C:\d\main.msix"], _downloads.GetDownload("a")!.DownloadedFiles.Select(f => f.Path));
        Assert.Equal(@"C:\d", _downloads.GetDownload("a")!.DownloadPath);
    }

    [Theory]
    [InlineData(PackageJobStage.Download, false, true)]
    [InlineData(PackageJobStage.Install, false, true)]
    [InlineData(PackageJobStage.Resolve, false, false)]
    [InlineData(PackageJobStage.Install, true, false)]
    public void TheReporter_KeepsDownloadAndInstallFailures(PackageJobStage stage, bool unexpected, bool kept)
    {
        var item = _downloads.AddDownload(Product("a"));
        var reporter = new DownloadItemJobReporter(_downloads, item, _dispatcher);

        reporter.Finished(new PackageJobResult(PackageJobOutcome.Failed, stage, Error: new IOException("failed"), Unexpected: unexpected));
        _dispatcher.Drain();

        Assert.Equal(kept, item.LastInstallError is not null);
        Assert.Equal(DownloadStatus.Failed, item.Status);
    }

    [Fact]
    public void TheReporter_DoesNotKeepAMissingPackage_SoTheRetryDownloadsAgain()
    {
        var item = _downloads.AddDownload(Product("a"));
        var reporter = new DownloadItemJobReporter(_downloads, item, _dispatcher);

        reporter.Finished(new PackageJobResult(
            PackageJobOutcome.Failed,
            PackageJobStage.Install,
            Error: new PackageDownloadException(PackageDownloadFailure.MissingPackage, "missing")));
        _dispatcher.Drain();

        Assert.Null(item.LastInstallError);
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
        var store = new MemoryDownloadListStore(new DownloadItem(TestLocalizer.Instance){
            ProductId = "a",
            Status = status,
            DownloadedFiles = [new() { Path = "recorded.msix" }],
        });
        using var downloads = new DownloadManagerService(_dispatcher, store, MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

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
            new DownloadItem(TestLocalizer.Instance){ ProductId = "a", Title = "Old", LastAccessedAt = new DateTime(2026, 1, 1) },
            new DownloadItem(TestLocalizer.Instance){ ProductId = "a", Title = "New", LastAccessedAt = new DateTime(2026, 2, 1) },
            new DownloadItem(TestLocalizer.Instance){ ProductId = "b", Title = "Other", LastAccessedAt = new DateTime(2025, 1, 1) });

        using var downloads = new DownloadManagerService(_dispatcher, store, MemoryDownloadListStore.DownloaderOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

        Assert.Equal(["New", "Other"], downloads.Downloads.Select(x => x.Title));
        Assert.Equal("New", downloads.GetDownload("a")!.Title);
    }

    [Theory]
    [InlineData(DownloadStatus.Completed)]
    [InlineData(DownloadStatus.Failed)]
    public void ClaimingAnEarlierRecord_ReplacesItsIntentAndCancelsTheNewJob(DownloadStatus earlier)
    {
        var item = _downloads.AddDownload(Product("a"));
        _downloads.SetStatus(item, earlier);
        _dispatcher.Drain();

        using var cts = new CancellationTokenSource();
        item.WasDownloadOnly = true;
        _downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts, isFromUpdateFlow: true);
        _dispatcher.Drain();
        Assert.False(item.WasDownloadOnly);
        Assert.True(item.IsFromUpdateFlow);
        Assert.Equal(DownloadStatus.Pending, item.Status);
        _dispatcher.Execute(() => _downloads.CancelDownload("a"));

        Assert.Equal(DownloadStatus.Cancelling, item.Status);
        Assert.True(cts.IsCancellationRequested);
    }
}
