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

    /// <summary>A unique downloads root no test creates; Remove/Reset cannot touch another run.</summary>
    public static IOptions<PackageDownloaderOptions> DownloaderOptions { get; } = Options.Create(
        new PackageDownloaderOptions { DownloadsRoot = Path.Combine(Path.GetTempPath(), "raven-tests-no-downloads-" + Guid.NewGuid().ToString("N")) });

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartingAJob_StoresItsVersionTargetBeforeUiDispatch(bool existingRecord)
    {
        if (existingRecord)
            _downloads.AddDownload(Product("a"));
        var target = new PackageVersionTarget("selected-update", "2.3.0.0", "x86", "Contoso_2.3.0.0_x86.msix");
        using var cts = new CancellationTokenSource();

        var item = _downloads.TryBeginJob(
            new("a", InstallerType.Packaged, Market.US, Lang.en, VersionTarget: target), cts);

        Assert.NotNull(item);
        Assert.Equal(target, item.VersionTarget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartingAnAutomaticOrBatchJob_ClearsTheEarlierVersionTarget(bool isFromUpdateFlow)
    {
        var item = _downloads.AddDownload(Product("a"));
        item.VersionTarget = new("selected-update", "2.3.0.0", "x86", "Contoso_2.3.0.0_x86.msix");
        using var cts = new CancellationTokenSource();

        var claimed = _downloads.TryBeginJob(
            new("a", InstallerType.Packaged, Market.US, Lang.en), cts, isFromUpdateFlow);

        Assert.Same(item, claimed);
        Assert.Null(item.VersionTarget);
    }

    [Fact]
    public void PackageVersions_OwnSeparateFolders_AndRemoveDeletesAllVersions()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-version-tests-" + Guid.NewGuid().ToString("N"));
        var options = Options.Create(new PackageDownloaderOptions { DownloadsRoot = root });
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(), options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        try
        {
            var planner = new DownloadPlanner(downloads, options);
            DownloadPlan Plan(string name) => planner.Plan(
                new FileEntry(name + ".msix", "http://127.0.0.1:9/" + name,
                    [new FileEntry("dependency.appx", "http://127.0.0.1:9/dependency", [])]),
                downloads.EnsureRecord("ONE", "WhatsApp", InstallerType.Packaged, null));

            var first = Plan("WhatsApp_1.0");
            var appDirectory = Path.Combine(root, "WhatsApp (ONE)");
            Assert.Equal(Path.Combine(appDirectory, "WhatsApp_1.0"), first.DownloadDirectory);
            void Seed(DownloadPlan plan)
            {
                Assert.Equal(Path.Combine(plan.DownloadDirectory, "Dependencies"), plan.DependenciesDirectory);
                foreach (var file in plan.Files)
                {
                    Assert.Equal(Path.Combine(plan.DownloadDirectory, ".blockmaps", Path.GetFileName(file.TargetPath)), file.BlockmapCacheDirectory);
                    Directory.CreateDirectory(Path.GetDirectoryName(file.TargetPath)!);
                    File.WriteAllText(file.TargetPath, plan.DownloadDirectory);
                    Directory.CreateDirectory(file.BlockmapCacheDirectory);
                    File.WriteAllText(Path.Combine(file.BlockmapCacheDirectory, "cache.xml"), "cache");
                }
            }
            Seed(first);
            var second = Plan("WhatsApp_2.0");
            Assert.Equal(Path.Combine(appDirectory, "WhatsApp_2.0"), second.DownloadDirectory);
            Assert.NotEqual(first.DependenciesDirectory, second.DependenciesDirectory);
            Seed(second);
            Assert.Equal(first.DownloadDirectory, File.ReadAllText(first.MainPackagePath));
            Assert.Equal(first.DownloadDirectory, File.ReadAllText(first.DependencyPaths.Single()));
            Assert.All(first.Files, file => Assert.Equal("cache", File.ReadAllText(Path.Combine(file.BlockmapCacheDirectory, "cache.xml"))));
            _dispatcher.Drain();
            _dispatcher.Execute(() => downloads.RemoveDownload("ONE"));
            Assert.False(Directory.Exists(appDirectory));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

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
        _dispatcher.Execute(() => _downloads.RemoveDownload("a"));

        _dispatcher.Drain();

        Assert.Empty(_downloads.Downloads);
        Assert.Null(_downloads.GetDownload("a"));
    }

    private Task<ResetDownloadsResult> Reset(DownloadManagerService downloads)
    {
        Task<ResetDownloadsResult> reset = null!;
        _dispatcher.Execute(() => reset = downloads.ResetAllDownloadsAsync());
        return reset;
    }

    private static DownloadManagerService WithFolders(TestUiDispatcher dispatcher, MemoryDownloadListStore store, string root) =>
        new(dispatcher, store, Options.Create(new PackageDownloaderOptions { DownloadsRoot = root }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);

    /// <summary>A downloads root holding one product folder with a package file per product.</summary>
    private static (string Root, DownloadItem[] Items) SeedFolders(params string[] productIds)
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-reset-tests-" + Guid.NewGuid().ToString("N"));
        var items = productIds.Select(id =>
        {
            var folder = Path.Combine(root, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "package.msix"), "package");
            return new DownloadItem(TestLocalizer.Instance) { ProductId = id, Title = id, DownloadPath = folder, Status = DownloadStatus.Completed };
        }).ToArray();
        return (root, items);
    }

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Fact]
    public async Task ResetBeforeQueuedInsertion_IsRefusedWithoutTouchingTheJob()
    {
        _downloads.AddDownload(Product("a"));
        using var cts = new CancellationTokenSource();
        _downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts);

        Assert.Equal(ResetDownloadsResult.Busy, await Reset(_downloads));
        _dispatcher.Drain();

        Assert.False(cts.IsCancellationRequested);
        Assert.NotNull(_downloads.GetDownload("a"));
        Assert.Single(_downloads.Downloads);
    }

    [Fact]
    public async Task ResetWhileACancellingJobStillHoldsItsWriter_KeepsFilesAndRecords()
    {
        var (root, items) = SeedFolders("a");
        var store = new MemoryDownloadListStore(items);
        using var downloads = WithFolders(_dispatcher, store, root);
        try
        {
            using var cts = new CancellationTokenSource();
            Assert.NotNull(downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts));
            _dispatcher.Drain();
            var package = Path.Combine(items[0].DownloadPath!, "package.msix");
            using (new FileStream(package, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                _dispatcher.Execute(() => downloads.CancelDownload("a"));
                Assert.True(cts.IsCancellationRequested);

                Assert.Equal(ResetDownloadsResult.Busy, await Reset(downloads));
            }
            Assert.True(File.Exists(package));
            Assert.Equal(DownloadStatus.Cancelling, downloads.GetDownload("a")!.Status);

            // Once the job has actually finished and released its claim, Reset may proceed.
            downloads.EndJob("a", cts);
            Assert.Equal(ResetDownloadsResult.Reset, await Reset(downloads));
            Assert.False(Directory.Exists(root));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task JobsStartedDuringResetCleanup_AreRefusedUntilItEnds()
    {
        var gate = new TaskCompletionSource();
        _store.SaveOverride = _ => gate.Task;
        _downloads.AddDownload(Product("a"));
        _dispatcher.Drain();
        var request = new PackageJobRequest("b", InstallerType.Packaged, Market.US, Lang.en);
        using var during = new CancellationTokenSource();
        using var after = new CancellationTokenSource();

        var reset = Reset(_downloads);
        Assert.False(reset.IsCompleted);
        Assert.Null(_downloads.TryBeginJob(request, during));
        Assert.Equal(ResetDownloadsResult.Busy, await Reset(_downloads));

        gate.SetResult();
        Assert.Equal(ResetDownloadsResult.Reset, await reset);
        Assert.Null(_downloads.GetDownload("b"));
        Assert.NotNull(_downloads.TryBeginJob(request, after));
    }

    [Fact]
    public async Task FailedCleanup_KeepsTheUndeletedRecordForARetry_AndReleasesTheReset()
    {
        var (root, items) = SeedFolders("a", "b");
        var store = new MemoryDownloadListStore(items);
        using var downloads = WithFolders(_dispatcher, store, root);
        try
        {
            var locked = Path.Combine(items[0].DownloadPath!, "package.msix");
            // Still blocks deletion, but tolerates a virus scanner reading the new file.
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Assert.Equal(ResetDownloadsResult.Failed, await Reset(downloads));

            Assert.Equal("a", Assert.Single(downloads.Downloads).ProductId);
            Assert.Null(downloads.GetDownload("b"));
            Assert.False(Directory.Exists(items[1].DownloadPath));
            using var cts = new CancellationTokenSource();
            Assert.NotNull(downloads.TryBeginJob(new("c", InstallerType.Packaged, Market.US, Lang.en), cts));
            downloads.EndJob("c", cts);
            _dispatcher.Drain();

            Assert.Equal(ResetDownloadsResult.Reset, await Reset(downloads));
            Assert.Empty(downloads.Downloads);
            Assert.False(Directory.Exists(root));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task FailedSave_FailsTheReset_AndReleasesIt()
    {
        _store.SaveOverride = _ => Task.FromException(new IOException("disk full"));
        _downloads.AddDownload(Product("a"));
        _dispatcher.Drain();

        Assert.Equal(ResetDownloadsResult.Failed, await Reset(_downloads));

        using var cts = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(new("b", InstallerType.Packaged, Market.US, Lang.en), cts));
    }

    [Fact]
    public async Task IdleReset_DeletesEveryDownloadAndSavesTheEmptyList()
    {
        var (root, items) = SeedFolders("a", "b");
        var store = new MemoryDownloadListStore(items);
        List<DownloadRecord>? saved = null;
        store.OnSave = records => saved = records;
        using var downloads = WithFolders(_dispatcher, store, root);
        try
        {
            Assert.Equal(ResetDownloadsResult.Reset, await Reset(downloads));

            Assert.Empty(downloads.Downloads);
            Assert.Null(downloads.GetDownload("a"));
            Assert.False(Directory.Exists(root));
            Assert.NotNull(saved);
            Assert.Empty(saved);
        }
        finally { DeleteRoot(root); }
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
