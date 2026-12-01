using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;
using Raven.Tests.AutoUpdate;
using Raven.Tests.Settings;
using Raven.Tests.Jobs;
using Raven.Tests.Updates;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed partial class AppViewModelTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductFailureAfterUnload_DoesNotPublishStaleFeedback(bool networkError)
    {
        var response = new TaskCompletionSource<Product>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = CreateModel();
        var loading = model.FetchProductAsync(Harness.ProductId, InstallerType.Packaged, _ => response.Task);
        model.Unload();
        response.SetException(networkError ? new HttpRequestException("Late network failure") : new IOException("Late lookup failure"));
        await loading;
        Assert.Null(_dialogs.LastTitle);
        Assert.False(model.IsOffline);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ManualUpdateCheckFailureHonorsPageLifetime(bool networkError, bool unload)
    {
        var architecture = new FixedArchitecture("x64");
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var response = new TaskCompletionSource<Result<IEnumerable<DCATPackage>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new StoreCatalogService(architecture, installed,
            new UpdateDetector(new FakeVersionLookup(), architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System))
        {
            LoadPackages = (_, _, _, _) => { entered.TrySetResult(); return response.Task; },
        };
        var model = CreateModel(installed, catalog: catalog);
        _product.Version = "2.0.0.0";
        try
        {
            await model.LoadAsync(_product);
            var check = model.CheckForUpdatesCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (unload) model.Unload();
            response.SetException(networkError ? new HttpRequestException("Late network failure") : new IOException("Late catalog failure"));
            await check.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(model.IsLoading);
            Assert.Equal(unload ? null : "AppPage_Error_CheckUpdatesTitle", _dialogs.LastTitle);
            Assert.Equal(unload ? "2.0.0.0" : null, _product.Version);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ManualUpdateCheckFeedbackHonorsUnloadDuringActionRefresh(bool catalogFailure, bool unload)
    {
        var architecture = new FixedArchitecture("x64");
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var package = UpdateDetectorTests.Catalog("2.0.0.0");
        package.AppVersion = null;
        var catalog = new StoreCatalogService(architecture, installed,
            new UpdateDetector(new FakeVersionLookup(), architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System))
        {
            LoadPackages = (_, _, _, _) => catalogFailure
                ? Task.FromException<Result<IEnumerable<DCATPackage>>>(new IOException("Catalog failure"))
                : Task.FromResult(Result<IEnumerable<DCATPackage>>.Success([package])),
        };
        var model = CreateModel(installed, catalog: catalog);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource<InstalledPackage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? check = null;
        try
        {
            await model.LoadAsync(_product);
            installed.OnFind = _ =>
            {
                if (!catalogFailure && ReferenceEquals(model.Product, _product))
                    return Task.FromResult<InstalledPackage?>(null); // The catalog's pre-display installed check.
                entered.TrySetResult();
                return released.Task;
            };
            check = model.CheckForUpdatesCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (unload) model.Unload();
            released.SetResult(null);
            await check.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(unload ? null : "AppPage_Error_CheckUpdatesTitle", _dialogs.LastTitle);
            Assert.False(model.IsLoading);
        }
        finally
        {
            model.Unload();
            released.TrySetResult(null);
            if (check is not null) await check;
        }
    }

    private readonly Harness _h = new();
    private readonly TestUiDispatcher _dispatcher = new();
    private readonly DownloadManagerService _downloads;
    private readonly PackageJobRunner _runner;
    private readonly AppDialogs _dialogs = new();
    private readonly FakeDownloader _downloader;
    private readonly FakeSchtasks _autoUpdateTasks = new();
    private readonly MemorySettingsStore _autoUpdateSettings = new();
    private readonly AutoUpdateService _autoUpdateService;
    private readonly EmptyInstalledPackages _autoUpdateInstalled = new();
    private readonly AutoUpdateSettingsViewModel _autoUpdate;
    private readonly ProductData _product = new()
    {
        ProductId = Harness.ProductId, Title = "Contoso", Description = "Details", PublisherName = "Contoso",
        Logo = new Image(string.Empty, "Transparent", 0, 0), Screenshots = [], Rating = 0, RatingCount = 0,
        InstallerType = InstallerType.Packaged,
    };

    public AppViewModelTests()
    {
        _autoUpdateService = _autoUpdateTasks.CreateService(_autoUpdateSettings);
        _autoUpdate = new(_autoUpdateService, _autoUpdateInstalled,
            () => new PersistentListStore<AutoUpdateRunSummary>(Path.Combine(_h.WorkDir, "auto-update-history.json"), AutoUpdateRunSummary.JsonTypeInfo, readOnly: true),
            TestLocalizer.Instance, NullLogger<AutoUpdateSettingsViewModel>.Instance);
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        _downloader = new(_downloads, _h.WorkDir);
        _runner = new(_h.Resolver, _downloader, _h.Installer, _downloads,
            NullLogger<PackageJobRunner>.Instance, _h.Registration);
    }

    private AppViewModel CreateModel(IInstalledPackages? installedPackages = null, DownloadManagerService? downloads = null,
        StoreCatalogService? catalog = null, PackageJobRunner? runner = null)
    {
        var architecture = new FixedArchitecture("x64");
        var installed = installedPackages ?? new EmptyInstalledPackages();
        var fe3 = new Fe3CatalogClient(architecture, new TestLocale(), NullLogger<Fe3CatalogClient>.Instance, TimeProvider.System);
        return new(catalog ?? new StoreCatalogService(architecture, installed,
                new UpdateDetector(fe3, architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System)),
            installed, _h.Registration, new Win32AppDiscovery(),
            new PackagedAppLauncher(NullLogger<PackagedAppLauncher>.Instance), new ShellLauncher(NullLogger<ShellLauncher>.Instance),
            runner ?? _runner, downloads ?? _downloads, new TestLocale(), _dialogs, NullLogger<AppViewModel>.Instance, _dispatcher, TestLocalizer.Instance, _h.Resolver, _autoUpdate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchProduct_TimeoutWithActiveToken_ShowsExistingError(bool networkError)
    {
        var model = CreateModel();
        try
        {
            await model.FetchProductAsync(Harness.ProductId, InstallerType.Packaged, token =>
            {
                Assert.False(token.IsCancellationRequested);
                return Task.FromException<Product>(new TaskCanceledException("server timeout",
                    networkError ? new HttpRequestException("network failure") : null));
            });

            Assert.Null(model.Product);
            Assert.Equal(networkError, model.IsOffline);
            Assert.Equal(networkError ? null : "AppPage_Error_LoadTitle", _dialogs.LastTitle);
            Assert.False(model.IsLoading);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task FetchProduct_UnloadCancellation_StaysSilent()
    {
        var model = CreateModel();
        var loading = model.FetchProductAsync(Harness.ProductId, InstallerType.Packaged, async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Product(_product, null);
        });
        Assert.True(model.IsLoading);
        model.Unload();
        await loading;

        Assert.Null(model.Product);
        Assert.False(model.IsOffline);
        Assert.Null(_dialogs.LastTitle);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task ReloadAfterUpdatingToAnEarlierManualCheck_OffersTheNewerVersion()
    {
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        // A record written by the old manual check still loads; its historical version is ignored.
        var record = Assert.Single(System.Text.Json.JsonSerializer.Deserialize(
            """[{"ProductId":"9NTEST","StoreVersion":"2.0.0.0","Status":7,"DownloadedFiles":[]}]""",
            DownloadRecord.JsonTypeInfo)!);
        var item = DownloadItem.FromRecord(record, TestLocalizer.Instance);
        item.ProductId = _product.ProductId;
        using var downloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(item),
            MemoryDownloadListStore.DownloaderOptions, NullLogger<DownloadManagerService>.Instance,
            TimeProvider.System, TestLocalizer.Instance);
        _dispatcher.Drain();
        var model = CreateModel(installed, downloads);
        try
        {
            _product.Version = "2.0.0.0";
            await model.LoadAsync(_product);
            Assert.Equal(AppAction.Update, model.PrimaryAction);

            installed.Version = "2.0.0.0"; // That update has now been installed.
            _product.Version = "3.0.0.0"; // Shared catalog pre-fetch confirms a newer version.
            await model.LoadAsync(_product);
            Assert.Equal("3.0.0.0", model.AppData.Version);
            Assert.Equal(AppAction.Update, model.PrimaryAction);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task FailedDownloadOnly_RetryKeepsIntentAndDependencyFilter_WithoutInstalling()
    {
        var model = CreateModel();
        await model.LoadAsync(_product);
        model.IgnoreDependencyFilter = true;
        _downloader.Outcome = PackageDownloadOutcome.Failed;
        _downloader.Error = new PackageDownloadException(PackageDownloadFailure.Stalled, "Transfer stalled");
        _dialogs.ConfirmResult = true;
        _dialogs.OnConfirm = () => _downloader.Outcome = PackageDownloadOutcome.Completed;
        Task job = Task.CompletedTask;
        try
        {
            _dispatcher.Execute(() => model.SelectActionCommand.Execute(AppAction.Download));
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal("AppPage_Error_DownloadFailedTitle", _dialogs.LastTitle);
            Assert.Equal(0, _dialogs.InstallRetryCalls);
            Assert.Equal(2, _h.Resolver.Calls);
            Assert.True(_h.Resolver.LastIgnoreDependencyFilter);
            Assert.True(_downloads.GetDownload(Harness.ProductId)!.WasDownloadOnly);
            Assert.Equal(DownloadStatus.Completed, _downloads.GetDownload(Harness.ProductId)!.Status);
            Assert.False(_h.Installer.WasCalled);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task InstallStageFailure_OffersInstallRetry()
    {
        var model = CreateModel();
        await model.LoadAsync(_product);
        _h.Installer.ThrowOnInstall = new InvalidOperationException("Deployment failed");
        Task job = Task.CompletedTask;
        try
        {
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal(1, _dialogs.InstallRetryCalls);
            Assert.Null(_dialogs.LastTitle);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task StaleInstallRetryDialog_DoesNotClearANewerJobsFailure()
    {
        var item = _downloads.AddDownload(_product);
        item.LastInstallError = new InvalidOperationException("Earlier install failure");
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        using var newer = new CancellationTokenSource();
        _dialogs.OnInstallRetry = () =>
        {
            Assert.NotNull(_downloads.TryBeginJob(new(Harness.ProductId, InstallerType.Packaged, Market.US, Lang.en), newer));
            _downloads.SetLastError(Harness.ProductId, new IOException("Newer download failure"), PackageJobStage.Download);
            _downloads.SetStatus(item, DownloadStatus.Failed);
            _downloads.EndJob(Harness.ProductId, newer);
        };
        var model = CreateModel();
        try
        {
            Task load = Task.CompletedTask;
            _dispatcher.Execute(() => load = model.LoadAsync(_product));
            await load;
            Assert.Equal("Newer download failure", item.LastInstallError?.Message);
            Assert.Equal(PackageJobStage.Download, item.PersistedError?.Stage);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task MissingMainPackageOnInstallRetry_RespectsDownloadOnly()
    {
        var item = _downloads.AddDownload(_product);
        item.WasDownloadOnly = true;
        item.LastInstallError = new InvalidOperationException("Install failed");
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        _dialogs.InstallRetryResult = new PackageInstallOptions();
        var model = CreateModel();
        try
        {
            Task load = Task.CompletedTask;
            _dispatcher.Execute(() => load = model.LoadAsync(_product));
            await load;
            _dispatcher.Drain();
            Assert.Equal(1, _dialogs.InstallRetryCalls);
            Assert.Equal(1, _h.Resolver.Calls);
            Assert.True(item.WasDownloadOnly);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.False(_h.Installer.WasCalled);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task MissingDependencyOnInstallRetry_RedownloadsWithoutAnotherRetryPrompt()
    {
        var item = _downloads.AddDownload(_product);
        var mainPath = Path.Combine(_h.WorkDir, Harness.MainFileName);
        Directory.CreateDirectory(_downloader.DependenciesDirectory);
        var dependencyPath = Path.Combine(_downloader.DependenciesDirectory, Harness.DependencyFileName);
        var verified = System.Text.Encoding.UTF8.GetBytes("verified payload");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(verified));
        foreach (var path in new[] { mainPath, dependencyPath })
        {
            File.WriteAllBytes(path, verified);
            _downloads.FileVerified(Harness.ProductId, path, hash, path == mainPath);
        }
        File.Delete(dependencyPath);
        item.LastInstallError = new InvalidOperationException("Install failed");
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        _dialogs.InstallRetryResult = new PackageInstallOptions();
        var model = CreateModel();
        try
        {
            Task load = Task.CompletedTask;
            _dispatcher.Execute(() => load = model.LoadAsync(_product));
            await load;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (item.Status != DownloadStatus.Completed && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                _dispatcher.Drain();
            }

            Assert.Equal(1, _dialogs.InstallRetryCalls);
            Assert.Empty(_dialogs.ConfirmTitles);
            Assert.Equal(1, _h.Resolver.Calls);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal([dependencyPath], _h.Installer.LastDependencies);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task LaterVisitAfterDownloadFailure_ShowsRetryWithoutAPopup()
    {
        var item = _downloads.AddDownload(_product);
        item.WasDownloadOnly = true;
        new DownloadItemJobReporter(_downloads, item, _dispatcher).Finished(
            new(PackageJobOutcome.Failed, PackageJobStage.Download,
                Error: new PackageDownloadException(PackageDownloadFailure.Stalled, "Transfer stalled")));
        _dispatcher.Drain();
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            Assert.Equal(AppAction.Retry, model.PrimaryAction);
            Assert.Equal(0, _dialogs.InstallRetryCalls);
            Assert.Null(_dialogs.LastTitle);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task QueuedBatchApp_IsFollowedAndStopCancelsItWithoutResolving()
    {
        var slots = new JobSlots();
        var held = new List<IDisposable>();
        for (var i = 0; i < JobSlots.Max; i++)
            held.Add(await slots.EnterAsync(TestContext.Current.CancellationToken));
        using var service = new BatchUpdateService(_runner, _downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, slots);
        var update = new UpdateItem(TestLocalizer.Instance) { ProductId = Harness.ProductId, Title = "Contoso" };
        var batch = service.UpdateAppsAsync([update], TestContext.Current.CancellationToken, _ => { }, Market.US, Lang.en);
        _dispatcher.Drain();
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            Assert.True(model.IsBusy);
            Assert.Same(_downloads.GetDownload(Harness.ProductId), model.ActiveDownload);
            await model.PrimaryActionCommand.ExecuteAsync(null);
            Assert.False(_h.Resolver.WasCalled);
            _dispatcher.Execute(() => model.StopCommand.Execute(null));
            await batch.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _dispatcher.Drain();
            Assert.Equal(DownloadStatus.Cancelled, _downloads.GetDownload(Harness.ProductId)!.Status);
            Assert.False(_h.Resolver.WasCalled);
            Assert.False(model.IsBusy);
        }
        finally
        {
            model.Unload();
            held.ForEach(slot => slot.Dispose());
        }
    }

    [Fact]
    public async Task AppWaitingForBatchSlot_IsFollowedAndCancelsBeforeRunning()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        _h.Resolver.OnResolve = () =>
        {
            if (Interlocked.Increment(ref count) == 5) entered.TrySetResult();
            gate.Wait(TestContext.Current.CancellationToken);
        };
        using var service = new BatchUpdateService(_runner, _downloads, NullLogger<BatchUpdateService>.Instance,
            _dispatcher, new JobSlots());
        var rows = Enumerable.Range(0, 5).Select(i => new UpdateItem(TestLocalizer.Instance)
            { ProductId = "running-" + i, Title = "Running" }).Append(
            new UpdateItem(TestLocalizer.Instance) { ProductId = Harness.ProductId, Title = "Contoso" }).ToList();
        var batch = service.UpdateAppsAsync(rows, TestContext.Current.CancellationToken,
            item => { if (item.ProductId == Harness.ProductId) cancelled.TrySetResult(); }, Market.US, Lang.en);
        var model = CreateModel();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            _dispatcher.Drain();
            await model.LoadAsync(_product);
            Assert.True(model.IsBusy);
            await model.PrimaryActionCommand.ExecuteAsync(null);
            _dispatcher.Execute(() => model.StopCommand.Execute(null));
            // Drain the terminal status and callback while all five slots are still occupied.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!cancelled.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                _dispatcher.Drain();
            }
            Assert.True(cancelled.Task.IsCompleted);
            Assert.Equal(DownloadStatus.Cancelled, _downloads.GetDownload(Harness.ProductId)!.Status);
            Assert.DoesNotContain(Harness.ProductId, _h.Resolver.Products);
        }
        finally
        {
            model.Unload();
            gate.Set();
            await batch;
            _dispatcher.Drain();
        }
    }

    [Fact]
    public async Task Stop_ReachesTheRunningJobsToken()
    {
        var model = CreateModel();
        await model.LoadAsync(_product);
        _h.Resolver.OnResolve = () =>
        {
            _dispatcher.Execute(() => model.StopCommand.Execute(null));
            _h.Resolver.LastToken.ThrowIfCancellationRequested();
        };
        try
        {
            _dispatcher.Execute(() => model.SelectActionCommand.Execute(AppAction.Download));
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.True(_h.Resolver.LastToken.IsCancellationRequested);
            Assert.Equal(DownloadStatus.Cancelled, _downloads.GetDownload(Harness.ProductId)!.Status);
        }
        finally { model.Unload(); }
    }

    private static readonly PackageVersionTarget X86Target = new("x86-build", "1.0.0.0", "x86", "contoso-x86.msix");
    private static readonly PackageVersionTarget OtherTarget = new("other-build", "2.0.0.0", "x64", "contoso-x64.msix");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedVersion_NewJobUsesTargetInsteadOfInstalledArchitecture(bool downloadOnly)
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "2.0.0.0" });
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            Assert.Equal(AppAction.Install, model.PrimaryAction);
            if (downloadOnly) model.SelectActionCommand.Execute(AppAction.Download);
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();

            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
            Assert.Equal("x86", _h.Resolver.LastArchRid);
            Assert.Equal(X86Target, _downloads.GetDownload(Harness.ProductId)!.VersionTarget);
            Assert.Equal(downloadOnly, _downloads.GetDownload(Harness.ProductId)!.WasDownloadOnly);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task AutomaticInstall_PreservesInstalledArchitecture()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            _product.Version = "2.0.0.0";
            await model.LoadAsync(_product);
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Null(_h.Resolver.LastVersionTarget);
            Assert.Equal("x64", _h.Resolver.LastArchRid);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task NewJob_CapturesPageChoiceBeforeRefreshingInstalledState()
    {
        var installed = new EmptyInstalledPackages();
        var model = CreateModel(installed);
        var entered = new TaskCompletionSource();
        var response = new TaskCompletionSource<InstalledPackage?>();
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            installed.OnFind = _ =>
            {
                entered.TrySetResult();
                installed.OnFind = null;
                return response.Task;
            };
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            model.SelectedVersion = OtherTarget;
            response.SetResult(null);
            await job;
            _dispatcher.Drain();
            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
        }
        finally { response.TrySetResult(null); model.Unload(); }
    }

    [Fact]
    public async Task RetryButton_UsesSavedJobTarget()
    {
        var item = _downloads.AddDownload(_product);
        item.VersionTarget = X86Target;
        item.WasDownloadOnly = true;
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            Assert.Equal(AppAction.Retry, model.PrimaryAction);
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RetryPresentation_RestoresVersionAcrossModeChanges(bool downloadOnly, bool exactTarget)
    {
        _product.Version = OtherTarget.Version;
        _product.Size = 10485760;
        _product.RevisionId = "2026-10-20T12:00:00Z";
        var saved = _downloads.AddDownload(_product);
        saved.VersionTarget = exactTarget ? X86Target : null;
        saved.WasDownloadOnly = downloadOnly;
        _downloads.SetStatus(saved, DownloadStatus.Failed);
        _dispatcher.Drain();
        using var restoredDownloads = new DownloadManagerService(_dispatcher, new MemoryDownloadListStore(saved),
            MemoryDownloadListStore.DownloaderOptions, NullLogger<DownloadManagerService>.Instance,
            TimeProvider.System, TestLocalizer.Instance);
        await restoredDownloads.InitializeAsync();
        var model = CreateModel(downloads: restoredDownloads);
        try
        {
            await model.LoadAsync(_product);
            Assert.Equal(AppAction.Retry, model.PrimaryAction);
            Assert.Null(model.SelectedVersion);
            Assert.False(model.HasSelectedVersion);
            Assert.Equal(exactTarget, model.HasVersionTarget);
            if (exactTarget)
            {
                Assert.NotEmpty(model.VersionTargetText);
                Assert.Equal(X86Target.Version, model.AppData.Version);
                Assert.Equal("N/A", model.AppData.Size);
                Assert.Equal("N/A", model.AppData.LastUpdated);
            }
            else
            {
                Assert.Empty(model.VersionTargetText);
                Assert.Equal(OtherTarget.Version, model.AppData.Version);
                Assert.NotEqual("N/A", model.AppData.Size);
                Assert.NotEqual("N/A", model.AppData.LastUpdated);
            }

            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            await model.SelectVersionCommand.ExecuteAsync(null); // Cancel preserves Retry.
            Assert.Equal(exactTarget ? X86Target : null, _dialogs.PreselectedVersion);
            Assert.Equal(AppAction.Retry, model.PrimaryAction);

            var changed = new List<string?>();
            model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            model.SelectActionCommand.Execute(downloadOnly ? AppAction.Install : AppAction.Download);
            Assert.Equal(exactTarget ? X86Target : null, model.SelectedVersion);
            Assert.Equal(exactTarget, model.HasVersionTarget);
            Assert.Equal(exactTarget ? X86Target.Version : OtherTarget.Version, model.AppData.Version);
            Assert.Contains(nameof(model.VersionTargetText), changed);
            Assert.Contains(nameof(model.HasVersionTarget), changed);

            model.SelectActionCommand.Execute(downloadOnly ? AppAction.Download : AppAction.Install);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(exactTarget ? X86Target : null, _dialogs.PreselectedVersion);
            Assert.Equal(exactTarget ? X86Target : null, restoredDownloads.GetDownload(Harness.ProductId)!.VersionTarget);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAlternativeAction_KeepsTheSavedBuild(bool originalDownloadOnly)
    {
        var item = _downloads.AddDownload(_product);
        item.VersionTarget = X86Target;
        item.WasDownloadOnly = originalDownloadOnly;
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            var action = originalDownloadOnly ? AppAction.Install : AppAction.Download;
            Assert.Contains(action, model.MenuActions);
            model.SelectActionCommand.Execute(action);
            Assert.Equal(X86Target, model.SelectedVersion);

            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();

            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
            Assert.Equal("x86", _h.Resolver.LastArchRid);
            Assert.Equal(action == AppAction.Download, item.WasDownloadOnly);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RetryVersionPicker_ExplicitLatestStartsAnAutomaticJob(bool originalDownloadOnly, bool switchMode)
    {
        var item = _downloads.AddDownload(_product);
        item.VersionTarget = X86Target;
        item.WasDownloadOnly = originalDownloadOnly;
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            var downloadOnly = originalDownloadOnly;
            if (switchMode)
            {
                downloadOnly = !downloadOnly;
                model.SelectActionCommand.Execute(downloadOnly ? AppAction.Download : AppAction.Install);
            }
            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            _dialogs.VersionResult = OtherTarget;
            await model.SelectVersionCommand.ExecuteAsync(null);

            Assert.Equal(X86Target, _dialogs.PreselectedVersion);
            Assert.Null(model.SelectedVersion);
            Assert.False(model.HasVersionTarget);
            Assert.Equal(downloadOnly ? AppAction.Download : AppAction.Install, model.PrimaryAction);
            Assert.Equal(X86Target, item.VersionTarget); // Choosing a version does not rewrite the failed job.

            _dialogs.VersionResult = null;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(_dialogs.PreselectedVersion);

            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Null(_h.Resolver.LastVersionTarget);
            Assert.Null(item.VersionTarget);
            Assert.Equal(downloadOnly, item.WasDownloadOnly);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task DownloadRetry_UsesJobsTargetAfterPageChoiceChanges()
    {
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            model.SelectActionCommand.Execute(AppAction.Download);
            _downloader.Outcome = PackageDownloadOutcome.Failed;
            _downloader.Error = new PackageDownloadException(PackageDownloadFailure.Stalled, "Transfer stalled");
            _dialogs.ConfirmResult = true;
            _dialogs.OnConfirm = () =>
            {
                model.SelectedVersion = OtherTarget;
                _downloader.Outcome = PackageDownloadOutcome.Completed;
            };
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal(2, _h.Resolver.Calls);
            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
            Assert.Equal(OtherTarget, model.SelectedVersion);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task StaleDownloadRetryDialog_DoesNotRestartANewerJob()
    {
        var model = CreateModel();
        using var newer = new CancellationTokenSource();
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            model.SelectActionCommand.Execute(AppAction.Download);
            _downloader.Outcome = PackageDownloadOutcome.Failed;
            _downloader.Error = new PackageDownloadException(PackageDownloadFailure.Stalled, "Transfer stalled");
            _dialogs.ConfirmResult = true;
            _dialogs.OnConfirm = () =>
            {
                var item = _downloads.TryBeginJob(new(Harness.ProductId, InstallerType.Packaged, Market.US, Lang.en,
                    VersionTarget: OtherTarget), newer)!;
                _downloads.SetStatus(item, DownloadStatus.Completed);
                _downloads.EndJob(Harness.ProductId, newer);
                _downloader.Outcome = PackageDownloadOutcome.Completed;
            };
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal(1, _h.Resolver.Calls);
            Assert.Equal(OtherTarget, _downloads.GetDownload(Harness.ProductId)!.VersionTarget);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task MissingFilesOnInstallRetry_RefetchesSavedTarget()
    {
        var item = _downloads.AddDownload(_product);
        item.VersionTarget = X86Target;
        item.WasDownloadOnly = true;
        item.LastInstallError = new InvalidOperationException("Install failed");
        _downloads.SetStatus(item, DownloadStatus.Failed);
        _dispatcher.Drain();
        _dialogs.InstallRetryResult = new PackageInstallOptions();
        var model = CreateModel();
        try
        {
            model.SelectedVersion = OtherTarget;
            Task load = Task.CompletedTask;
            _dispatcher.Execute(() => load = model.LoadAsync(_product));
            await load;
            _dispatcher.Drain();
            Assert.Equal(X86Target, _h.Resolver.LastVersionTarget);
            Assert.Equal(X86Target, item.VersionTarget);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionPicker_LatestMatchesAutomaticInstallForNonNativeInstalledPackage(bool retry)
    {
        _product.PackageFamilyName = "Contoso_pfn";
        _product.Version = "1.0.0.0"; // Catalog correctly describes the installed architecture.
        if (retry)
        {
            var item = _downloads.AddDownload(_product);
            item.VersionTarget = X86Target;
            item.Status = DownloadStatus.Failed;
        }
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0", Architecture = "x86" });
        _h.Resolver.OnGetVersions = () => Task.FromResult(DownloadUrlResolver.GetPackagedVersions(
            PickerContext(_h.Resolver.LastVersionsArchRid ?? "x64")));
        _h.Resolver.OnResolve = () =>
        {
            var context = PickerContext(_h.Resolver.LastArchRid ?? "x64");
            _h.Resolver.Entry = DownloadUrlResolver.ResolvePackagedAsync(context, false, _h.Resolver.LastVersionTarget,
                (update, dependencies) => Task.FromResult<FileEntry?>(new(update.FileName, "https://example.test/main", dependencies)))
                .GetAwaiter().GetResult().Entry;
        };
        try
        {
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null);
            var latest = _dialogs.VersionChoices![0];
            Assert.True(latest.IsLatest);
            Assert.Equal("1.0.0.0", latest.Target.Version);
            Assert.Equal("x86", latest.Target.Architecture);

            _dialogs.VersionResult = latest.Target;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(model.SelectedVersion);
            Assert.False(model.HasVersionTarget);
            model.SelectActionCommand.Execute(AppAction.Install);
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();

            Assert.Null(_h.Resolver.LastVersionTarget);
            Assert.Equal("x86", _h.Resolver.LastArchRid);
            Assert.Equal(latest.Target.FileName, _h.Resolver.Entry!.FileName);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionPicker_ModeSwitchRefreshesAutomaticArchitectureAndCachesMatchingList(bool retry)
    {
        if (retry)
        {
            var item = _downloads.AddDownload(_product);
            item.VersionTarget = X86Target;
            item.WasDownloadOnly = true;
            item.Status = DownloadStatus.Failed;
        }
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0", Architecture = "x86" });
        var lookups = 0;
        _h.Resolver.OnGetVersions = () =>
        {
            lookups++;
            return Task.FromResult(DownloadUrlResolver.GetPackagedVersions(
                PickerContext(_h.Resolver.LastVersionsArchRid ?? "x64")));
        };
        try
        {
            await model.LoadAsync(_product);
            if (!retry) model.SelectActionCommand.Execute(AppAction.Download);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal("x64", _dialogs.VersionChoices![0].Target.Architecture);
            Assert.Equal(retry ? X86Target : null, _dialogs.PreselectedVersion);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(1, lookups);

            model.SelectActionCommand.Execute(AppAction.Install);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal("x86", _dialogs.VersionChoices![0].Target.Architecture);
            Assert.Equal(2, lookups);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(2, lookups);

            model.SelectActionCommand.Execute(AppAction.Download);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal("x64", _dialogs.VersionChoices![0].Target.Architecture);
            Assert.Equal(3, lookups);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_LatestKeepsDownloadModeAfterAnExplicitVersion()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0", Architecture = "x86" });
        _h.Resolver.OnGetVersions = () => Task.FromResult(DownloadUrlResolver.GetPackagedVersions(
            PickerContext(_h.Resolver.LastVersionsArchRid ?? "x64")));
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            model.SelectActionCommand.Execute(AppAction.Download);
            await model.SelectVersionCommand.ExecuteAsync(null);
            _dialogs.VersionResult = _dialogs.VersionChoices![0].Target;
            await model.SelectVersionCommand.ExecuteAsync(null);

            Assert.Null(model.SelectedVersion);
            Assert.Equal(AppAction.Download, model.PrimaryAction);
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Null(_h.Resolver.LastVersionTarget);
            Assert.Null(_h.Resolver.LastArchRid);
            Assert.True(_downloads.GetDownload(Harness.ProductId)!.WasDownloadOnly);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_UnloadDuringInstalledLookupDiscardsTheResult()
    {
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0", Architecture = "x86" };
        var model = CreateModel(installed);
        var response = new TaskCompletionSource<InstalledPackage?>();
        CancellationToken lookupToken = default;
        Task picking = Task.CompletedTask;
        try
        {
            await model.LoadAsync(_product);
            installed.OnFind = token => { lookupToken = token; return response.Task; };
            _h.Resolver.VersionsResult = new([OtherTarget]);
            picking = model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(_dialogs.VersionChoices);
            Assert.True(lookupToken.CanBeCanceled);
            model.Unload();
            Assert.True(lookupToken.IsCancellationRequested);
            response.SetResult(new("Contoso_pfn", "Contoso", new System.Version("1.0.0.0"), "x86"));
            await picking;
            Assert.Null(_dialogs.VersionChoices);
            Assert.False(model.IsLoading);
        }
        finally { response.TrySetResult(null); await picking; model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_ModeChangeDuringLookupDiscardsStaleRows()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0", Architecture = "x86" });
        var response = new TaskCompletionSource<VersionListResult>();
        Task picking = Task.CompletedTask;
        try
        {
            await model.LoadAsync(_product);
            _h.Resolver.OnGetVersions = () => response.Task;
            picking = model.SelectVersionCommand.ExecuteAsync(null);
            model.SelectActionCommand.Execute(AppAction.Download);
            response.SetResult(DownloadUrlResolver.GetPackagedVersions(PickerContext("x86")));
            await picking;
            Assert.Null(_dialogs.VersionChoices);

            _h.Resolver.OnGetVersions = () => Task.FromResult(DownloadUrlResolver.GetPackagedVersions(
                PickerContext(_h.Resolver.LastVersionsArchRid ?? "x64")));
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal("x64", _dialogs.VersionChoices![0].Target.Architecture);
        }
        finally { response.TrySetResult(new([])); await picking; model.Unload(); }
    }

    private static Fe3CatalogClient.PackagedSelectionContext PickerContext(string architecture)
    {
        var updates = new[] { ("x64", "2.0.0.0"), ("x86", "1.0.0.0") }.Select(build =>
            new FE3Handler.SyncUpdatesResponse.Update
            {
                UpdateID = build.Item1 + "-picker",
                RevisionNumber = "1",
                Digest = "digest",
                IsFramework = false,
                FileName = $"Contoso_{build.Item2}_{build.Item1}__publisher.msix",
                PackageIdentityName = "Contoso",
                Version = StoreListings.Library.Version.Parse(build.Item2, null),
                TargetPlatforms = [],
            }).ToArray();
        var cookie = new FE3Handler.Cookie { CookieData = "cookie", Expiration = "" };
        return new(updates, cookie, FE3OSArch.AMD64, StoreListings.Library.Version.Parse("10.0.26100.0", null),
            architecture, new() { Updates = updates, Bundles = [], NewCookie = cookie }, StoreRing.Retail);
    }

    [Fact]
    public async Task VersionPicker_AppliesNonLatestChoiceAndLatestRestoresAutomaticMode()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(_product);
            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            _dialogs.VersionResult = X86Target;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(X86Target, model.SelectedVersion);
            Assert.True(model.HasSelectedVersion);
            Assert.False(model.CheckForUpdatesCommand.CanExecute(null));
            Assert.Equal(2, _dialogs.VersionChoices!.Count);
            Assert.False(model.IsLoading);

            _dialogs.VersionResult = null;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(X86Target, model.SelectedVersion);
            Assert.Equal(X86Target, _dialogs.PreselectedVersion);
            _dialogs.VersionResult = OtherTarget; // The first row is the automatic Latest choice.
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(model.SelectedVersion);
            Assert.False(model.HasSelectedVersion);
            Assert.Empty(model.VersionTargetText);
            Assert.True(model.CheckForUpdatesCommand.CanExecute(null));
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("2026-10-20T12:00:00Z", 10485760L)]
    public async Task VersionPicker_UpdatesDetailsAndLatestRestoresCatalogDetails(string? lastUpdated, long? size)
    {
        var model = CreateModel();
        _product.Version = OtherTarget.Version;
        _product.RevisionId = lastUpdated;
        _product.Size = size;
        try
        {
            await model.LoadAsync(_product);
            var catalogDetails = (model.AppData.Version, model.AppData.Size, model.AppData.LastUpdated);
            var changed = new List<string?>();
            model.AppData.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);

            _dialogs.VersionResult = X86Target;
            await model.SelectVersionCommand.ExecuteAsync(null);

            Assert.Equal(X86Target.Version, model.AppData.Version);
            Assert.Equal("N/A", model.AppData.Size);
            Assert.Equal("N/A", model.AppData.LastUpdated);
            Assert.Contains(nameof(AppInfo.Version), changed);
            Assert.Equal(OtherTarget.Version, _product.Version);
            Assert.Equal(size, _product.Size);
            Assert.Equal(lastUpdated, _product.RevisionId);
            var selectedDetails = (model.AppData.Version, model.AppData.Size, model.AppData.LastUpdated);

            _dialogs.VersionResult = null;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(selectedDetails, (model.AppData.Version, model.AppData.Size, model.AppData.LastUpdated));

            _dialogs.VersionResult = OtherTarget;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(model.SelectedVersion);
            Assert.Equal(catalogDetails, (model.AppData.Version, model.AppData.Size, model.AppData.LastUpdated));
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_LatestRestoresAutomaticInstallAndInstalledArchitecture()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            _product.Version = "2.0.0.0";
            await model.LoadAsync(_product);
            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            _dialogs.VersionResult = X86Target;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(AppAction.Install, model.PrimaryAction);

            _dialogs.VersionResult = OtherTarget;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(model.SelectedVersion);
            Assert.Equal(AppAction.Update, model.PrimaryAction);

            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Null(_h.Resolver.LastVersionTarget);
            Assert.Equal("x64", _h.Resolver.LastArchRid);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_InstalledBuildOffersOpen_AndAnotherBuildOffersInstall()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            _product.Version = "2.0.0.0";
            await model.LoadAsync(_product);
            var installedBundle = new PackageVersionTarget("bundle-build", "1.0.0.0", "neutral", "contoso.msixbundle");
            _h.Resolver.VersionsResult = new([OtherTarget, installedBundle, X86Target]);

            _dialogs.VersionResult = installedBundle;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(AppAction.Open, model.PrimaryAction);

            _dialogs.VersionResult = X86Target;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(AppAction.Install, model.PrimaryAction);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task SelectedVersion_PreventsUpdateChecksUntilLatestIsChosen()
    {
        var architecture = new FixedArchitecture("x64");
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var calls = 0;
        var catalog = new StoreCatalogService(architecture, installed,
            new UpdateDetector(new FakeVersionLookup(), architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System))
        {
            LoadPackages = (_, _, _, _) =>
            {
                calls++;
                return Task.FromException<Result<IEnumerable<DCATPackage>>>(new IOException("Catalog failure"));
            },
        };
        var model = CreateModel(installed, catalog: catalog);
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            Assert.False(model.CheckForUpdatesCommand.CanExecute(null));
            await model.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(0, calls);
            Assert.False(model.IsLoading);
            Assert.Equal(X86Target, model.SelectedVersion);
            Assert.Null(_dialogs.LastTitle);

            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            _dialogs.VersionResult = OtherTarget;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.True(model.CheckForUpdatesCommand.CanExecute(null));
            await model.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(1, calls);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_ReopeningReusesTheListWithoutLoadingThePage()
    {
        var model = CreateModel();
        var lookups = 0;
        var reloaded = false;
        _h.Resolver.OnGetVersions = () =>
        {
            lookups++;
            return Task.FromResult(new VersionListResult([OtherTarget, X86Target]));
        };
        try
        {
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null); // Cancel still retains the fetched list.
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.IsLoading) && model.IsLoading)
                    reloaded = true;
            };

            _dialogs.VersionResult = X86Target;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(X86Target, model.SelectedVersion);

            _dialogs.VersionResult = OtherTarget;
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(X86Target, _dialogs.PreselectedVersion);
            Assert.Null(model.SelectedVersion);
            Assert.Equal(1, lookups);
            Assert.False(reloaded);
        }
        finally { model.Unload(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionPicker_FailedOrEmptyLookupIsRetried(bool empty)
    {
        var model = CreateModel();
        var lookups = 0;
        _h.Resolver.OnGetVersions = () => Task.FromResult(++lookups == 1
            ? new VersionListResult([], empty ? null : DownloadUrlFailureReason.StoreQueryFailed)
            : new VersionListResult([OtherTarget]));
        try
        {
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(_dialogs.VersionChoices);

            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal(OtherTarget, Assert.Single(_dialogs.VersionChoices!).Target);
            Assert.Equal(2, lookups);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_ReloadedProductFetchesFreshList()
    {
        var model = CreateModel();
        var lookups = 0;
        _h.Resolver.OnGetVersions = () => Task.FromResult(new VersionListResult(
            ++lookups == 1 ? [OtherTarget] : [X86Target]));
        try
        {
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null);
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null);

            Assert.Equal(X86Target, Assert.Single(_dialogs.VersionChoices!).Target);
            Assert.Equal(2, lookups);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_ExplicitUpdateCheckDiscardsTheListEvenIfCheckFails()
    {
        var architecture = new FixedArchitecture("x64");
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var checks = 0;
        var catalog = new StoreCatalogService(architecture, installed,
            new UpdateDetector(new FakeVersionLookup(), architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System))
        {
            LoadPackages = (_, _, _, _) =>
            {
                checks++;
                return Task.FromException<Result<IEnumerable<DCATPackage>>>(new IOException("Catalog failure"));
            },
        };
        var model = CreateModel(installed, catalog: catalog);
        var lookups = 0;
        _h.Resolver.OnGetVersions = () => Task.FromResult(new VersionListResult(
            ++lookups == 1 ? [OtherTarget] : [X86Target]));
        try
        {
            await model.LoadAsync(_product);
            await model.SelectVersionCommand.ExecuteAsync(null);
            await model.CheckForUpdatesCommand.ExecuteAsync(null);
            await model.SelectVersionCommand.ExecuteAsync(null);

            Assert.Equal(1, checks);
            Assert.Equal(X86Target, Assert.Single(_dialogs.VersionChoices!).Target);
            Assert.Equal(2, lookups);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_KeepsAppContentVisibleWhileChoosing()
    {
        var model = CreateModel();
        var result = new TaskCompletionSource<PackageVersionTarget?>();
        Task picking = Task.CompletedTask;
        try
        {
            await model.LoadAsync(_product);
            _h.Resolver.VersionsResult = new([OtherTarget, X86Target]);
            _dialogs.VersionGate = result.Task;

            picking = model.SelectVersionCommand.ExecuteAsync(null);

            Assert.NotNull(_dialogs.VersionChoices);
            Assert.False(model.IsLoading);
            Assert.True(model.IsContentVisible);
            Assert.False(model.SelectVersionCommand.CanExecute(null));
        }
        finally
        {
            result.TrySetResult(null);
            await picking;
            model.Unload();
        }
    }

    [Fact]
    public async Task VersionPicker_DiscardsDialogResultAfterUnload()
    {
        var model = CreateModel();
        await model.LoadAsync(_product);
        model.SelectedVersion = OtherTarget;
        _h.Resolver.VersionsResult = new([X86Target]);
        var result = new TaskCompletionSource<PackageVersionTarget?>();
        _dialogs.VersionGate = result.Task;
        var picking = model.SelectVersionCommand.ExecuteAsync(null);
        model.Unload();
        result.SetResult(X86Target);
        await picking;
        Assert.Null(model.SelectedVersion);
        Assert.False(model.HasSelectedVersion);
    }

    [Fact]
    public async Task VersionPicker_DiscardsListAfterUnload()
    {
        var model = CreateModel();
        await model.LoadAsync(_product);
        var result = new TaskCompletionSource<VersionListResult>();
        _h.Resolver.OnGetVersions = () => result.Task;
        var picking = model.SelectVersionCommand.ExecuteAsync(null);
        Assert.True(model.IsLoading);
        model.Unload();
        result.SetResult(new([X86Target]));
        await picking;
        Assert.Null(_dialogs.VersionChoices);
        Assert.Null(model.SelectedVersion);
        Assert.False(model.IsLoading);
    }

    [Theory]
    [InlineData("neutral", null)]
    [InlineData("x86", "x86")]
    public async Task SelectedTarget_DoesNotConsultInstalledArchitecture(string architecture, string? expectedRid)
    {
        var installed = new EmptyInstalledPackages { Version = "2.0.0.0" };
        var model = CreateModel(installed);
        var target = X86Target with { Architecture = architecture };
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = target;
            Task job = Task.CompletedTask;
            _dispatcher.Execute(() => job = model.PrimaryActionCommand.ExecuteAsync(null));
            await job;
            _dispatcher.Drain();
            Assert.Equal(expectedRid, _h.Resolver.LastArchRid);
            Assert.Equal(target, _h.Resolver.LastVersionTarget);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task VersionPicker_DisabledWhileFollowingAJob()
    {
        using var cts = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(new(Harness.ProductId, InstallerType.Packaged, Market.US, Lang.en), cts));
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            Assert.False(model.SelectVersionCommand.CanExecute(null));
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Null(_dialogs.VersionChoices);
        }
        finally { model.Unload(); _downloads.EndJob(Harness.ProductId, cts); }
    }

    [Fact]
    public async Task VersionPicker_FailureUsesExistingMessageAndRetainsChoice()
    {
        var model = CreateModel();
        try
        {
            await model.LoadAsync(_product);
            model.SelectedVersion = X86Target;
            _h.Resolver.VersionsResult = new([], DownloadUrlFailureReason.StoreQueryFailed);
            await model.SelectVersionCommand.ExecuteAsync(null);
            Assert.Equal("AppPage_Error_StoreQueryFailedTitle", _dialogs.LastTitle);
            Assert.Null(_dialogs.VersionChoices);
            Assert.Equal(X86Target, model.SelectedVersion);
            Assert.False(model.IsLoading);
        }
        finally { model.Unload(); }
    }

    public void Dispose() { _downloads.Dispose(); _h.Dispose(); }

    private sealed class EmptyInstalledPackages : IInstalledPackages
    {
        public IReadOnlyList<InstalledPackage> Apps { get; set; } = [];
        public string? Version { get; set; }
        public string Architecture { get; set; } = "x64";
        public Func<CancellationToken, Task<InstalledPackage?>>? OnFind { get; set; }
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Apps);
        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            OnFind?.Invoke(cancellationToken) ?? Task.FromResult(Version is null ? null : new InstalledPackage("Contoso_pfn", "Contoso", System.Version.Parse(Version), Architecture));
    }

    private sealed class AppDialogs : IDialogService
    {
        public string? LastTitle { get; private set; }
        public PackageVersionTarget? VersionResult { get; set; }
        public Task<PackageVersionTarget?>? VersionGate { get; set; }
        public IReadOnlyList<VersionChoice>? VersionChoices { get; private set; }
        public PackageVersionTarget? PreselectedVersion { get; private set; }
        public Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<VersionChoice> choices, PackageVersionTarget? selected)
        {
            VersionChoices = choices;
            PreselectedVersion = selected;
            return VersionGate ?? Task.FromResult(VersionResult);
        }
        public int InstallRetryCalls { get; private set; }
        public List<string> ConfirmTitles { get; } = [];
        public bool ConfirmResult { get; set; }
        public Action? OnConfirm { get; set; }
        public PackageInstallOptions? InstallRetryResult { get; set; }
        public Action? OnInstallRetry { get; set; }
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task CheckForAppUpdatesOnStartupAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task ShowMessageAsync(string title, string message)
        { LastTitle = title; return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false)
        { LastTitle = title; ConfirmTitles.Add(title); OnConfirm?.Invoke(); return Task.FromResult(ConfirmResult); }
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current)
        { InstallRetryCalls++; OnInstallRetry?.Invoke(); return Task.FromResult(InstallRetryResult); }
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
        public Task<CloseChoice> AskCloseWhileBusyAsync() => Task.FromResult(CloseChoice.Stay);
        public Task<bool> ConfirmStopWorkAsync() => Task.FromResult(true);
        public Task<bool> AskDownloadRetryAsync(Exception error) => ConfirmAsync(
            "AppPage_Error_DownloadFailedTitle", error.Message, "AppPage_Btn_Retry", "Common_Cancel");
    }
}
