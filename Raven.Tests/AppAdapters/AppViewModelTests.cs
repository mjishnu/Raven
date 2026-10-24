using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Models;
using Raven.Services;
using Raven.Tests.Jobs;
using Raven.Tests.Updates;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class AppViewModelTests : IDisposable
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
        var installed = new EmptyInstalledPackages();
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
        var installed = new EmptyInstalledPackages();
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
    private readonly ProductData _product = new()
    {
        ProductId = Harness.ProductId, Title = "Contoso", Description = "Details", PublisherName = "Contoso",
        Logo = new Image(string.Empty, "Transparent", 0, 0), Screenshots = [], Rating = 0, RatingCount = 0,
        InstallerType = InstallerType.Packaged,
    };

    public AppViewModelTests()
    {
        _downloads = new(_dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        _downloader = new(_downloads, _h.WorkDir);
        _runner = new(_h.Resolver, _downloader, _h.Installer, _downloads,
            NullLogger<PackageJobRunner>.Instance, _h.Registration);
    }

    private AppViewModel CreateModel(IInstalledPackages? installedPackages = null, DownloadManagerService? downloads = null,
        StoreCatalogService? catalog = null)
    {
        var architecture = new FixedArchitecture("x64");
        var installed = installedPackages ?? new EmptyInstalledPackages();
        var fe3 = new Fe3CatalogClient(architecture, NullLogger<Fe3CatalogClient>.Instance, TimeProvider.System);
        return new(catalog ?? new StoreCatalogService(architecture, installed,
                new UpdateDetector(fe3, architecture, _h.Registration), new DcatPrefetchCache(TimeProvider.System)),
            installed, _h.Registration, new Win32AppDiscovery(),
            new PackagedAppLauncher(NullLogger<PackagedAppLauncher>.Instance), new ShellLauncher(NullLogger<ShellLauncher>.Instance),
            _runner, downloads ?? _downloads, new TestLocale(), _dialogs, NullLogger<AppViewModel>.Instance, _dispatcher, TestLocalizer.Instance);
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
        var sessionLock = new UpdateSessionLock(new RavenPaths(_h.WorkDir, _h.WorkDir), TimeProvider.System);
        await using var held = await sessionLock.AcquireAsync(TestContext.Current.CancellationToken);
        using var service = new BatchUpdateService(_runner, _downloads, NullLogger<BatchUpdateService>.Instance, _dispatcher, sessionLock);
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
        finally { model.Unload(); }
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
            _dispatcher, new UpdateSessionLock(new RavenPaths(_h.WorkDir, _h.WorkDir), TimeProvider.System));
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

    public void Dispose() { _downloads.Dispose(); _h.Dispose(); }

    private sealed class EmptyInstalledPackages : IInstalledPackages
    {
        public string? Version { get; set; }
        public Func<CancellationToken, Task<InstalledPackage?>>? OnFind { get; set; }
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledPackage>>([]);
        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            OnFind?.Invoke(cancellationToken) ?? Task.FromResult(Version is null ? null : new InstalledPackage("Contoso_pfn", "Contoso", System.Version.Parse(Version), "x64"));
    }

    private sealed class AppDialogs : IDialogService
    {
        public string? LastTitle { get; private set; }
        public int InstallRetryCalls { get; private set; }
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
        { LastTitle = title; OnConfirm?.Invoke(); return Task.FromResult(ConfirmResult); }
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current)
        { InstallRetryCalls++; OnInstallRetry?.Invoke(); return Task.FromResult(InstallRetryResult); }
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
        public Task<bool> AskDownloadRetryAsync(Exception error) => ConfirmAsync(
            "AppPage_Error_DownloadFailedTitle", error.Message, "AppPage_Btn_Retry", "Common_Cancel");
    }
}
