using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Models;
using Raven.Services;
using Raven.ViewModels;
using Raven.Tests.AppAdapters;
using Raven.Tests.AutoUpdate;
using Raven.Tests.Downloads;
using Raven.Tests.Installation;
using Raven.Tests.Jobs;
using Raven.Tests.Settings;
using Raven.Tests.Updates;
using Raven.Updater;
using StoreListings.Library;
using Version = System.Version;

namespace Raven.Tests.ReviewEvidence;

// Regressions promoted from the opt-in review evidence; historical N1/C3 cases are excluded.
// All filesystem effects are confined to unique directories under the runner's TEMP.
public sealed class ReliabilityCorrectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("raven-review-").FullName;
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private string PathAt(string name) => Path.Combine(_root, name);

    private static DownloadManagerService Manager(IUiDispatcher dispatcher, MemoryDownloadListStore store, string root) =>
        new(dispatcher, store, Options.Create(new PackageDownloaderOptions { DownloadsRoot = root }),
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
    private static DownloadItem Item(string id, string directory) =>
        new(TestLocalizer.Instance) { ProductId = id, Title = id, DownloadPath = directory, Status = DownloadStatus.Completed };
    private static Task<ResetDownloadsResult> Reset(TestUiDispatcher dispatcher, DownloadManagerService manager)
    {
        Task<ResetDownloadsResult> result = null!;
        dispatcher.Execute(() => result = manager.ResetAllDownloadsAsync());
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C1CancelDuringVersionLookupMustNotCallInstaller(bool recordedRetry)
    {
        using var h = new Harness();
        if (recordedRetry) await h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var installer = new SuspendedInstaller();
        var runner = new PackageJobRunner(h.Resolver, h.Downloader, installer, h.Records,
            NullLogger<PackageJobRunner>.Instance, h.Registration);
        using var cancel = new CancellationTokenSource();
        var operation = recordedRetry
            ? runner.InstallDownloadedAsync(h.Request, h.Reporter, cancel.Token)
            : runner.RunAsync(h.Request, h.Reporter, cancel.Token);
        await installer.LookupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancel.Cancel();
        installer.ResumeLookup.SetResult(null);
        await operation;
        Assert.Equal(0, installer.InstallCalls);
    }

    private sealed class SuspendedInstaller : IPackageInstaller
    {
        public TaskCompletionSource LookupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Version?> ResumeLookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int InstallCalls { get; private set; }
        public Task<Version?> GetInstalledVersionAsync(string? family, CancellationToken token)
        { LookupEntered.TrySetResult(); return ResumeLookup.Task; }
        public Task<InstallOutcome> InstallAsync(string main, IReadOnlyList<string> dependencies, IProgress<int> progress,
            PackageInstallOptions options, CancellationToken token)
        { InstallCalls++; return Task.FromResult(InstallOutcome.Registered); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C2UnusableBlockHashesMustFallBackToFullGet(bool correctHashes)
    {
        using var server = new LocalHttpServer { HonorRanges = true };
        using var http = new HttpClient();
        var body = Encoding.UTF8.GetBytes("valid full package");
        var hash = Convert.ToBase64String(SHA256.HashData(correctHashes ? body : Encoding.UTF8.GetBytes("wrong")));
        var xml = "<BlockMap xmlns=\"http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable\">"
            + "<AppxBlockTable BlockSize=\"4096\"><Block Hash=\"" + hash + "\" /></AppxBlockTable></BlockMap>";
        File.WriteAllText(PathAt("BlockMap.xml"), xml);
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"), "BlockMap.xml blockmap.cab")
        { WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using (var process = Process.Start(psi)!)
        {
            await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        var cab = File.ReadAllBytes(PathAt("blockmap.cab"));
        server.Respond = path => path == "pkg" ? (200, body) : (200, cab);
        var target = PathAt("package.msix");
        File.WriteAllText(target, "old bytes");
        var errors = new List<Exception>();
        // Run a second attempt to distinguish a recoverable optimization from repeated failure.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await DeltaDownloadHelper.ApplyDeltaUsingBlockmapAsync(http, server.Url("pkg"), target,
                    server.Url("map.cab"), null, PathAt("cache"),
                    TestContext.Current.CancellationToken);
            }
            catch (InvalidDataException error) { errors.Add(error); }
        }
        Assert.True(errors.Count == 0,
            $"attempt errors={errors.Count}; full GETs={server.Requests.Count(r => r.Method == "GET" && r.Path == "pkg" && r.Range is null)}; "
            + string.Join("; ", errors.Select(e => e.Message)));
        Assert.Equal(body, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task C4FailedIndividualDeleteMustRetainRecordAndSnapshot()
    {
        var dispatcher = new TestUiDispatcher();
        var directory = Directory.CreateDirectory(PathAt("download")).FullName;
        var file = Path.Combine(directory, "app.msix");
        File.WriteAllText(file, "locked installer");
        List<DownloadRecord>? saved = null;
        var store = new MemoryDownloadListStore(Item("one", directory)) { OnSave = rows => saved = rows };
        using var manager = Manager(dispatcher, store, _root);
        dispatcher.Drain();
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            dispatcher.Execute(() => manager.RemoveDownload("one"));
        await manager.FlushAsync();
        Assert.True(File.Exists(file), "test precondition: locked file remains");
        Assert.True(manager.GetDownload("one") is not null && saved?.Any(r => r.ProductId == "one") == true,
            $"record retained={manager.GetDownload("one") is not null}; persisted rows={saved?.Count}");
    }

    [Fact]
    public async Task C5FailedHistoryLoadMustRefuseResetAndPreserveFiles()
    {
        var dispatcher = new TestUiDispatcher();
        var root = Directory.CreateDirectory(PathAt("downloads")).FullName;
        var file = Path.Combine(root, "keep.msix");
        File.WriteAllText(file, "unread history owns this");
        var saves = 0;
        var store = new MemoryDownloadListStore { LoadError = new IOException("injected load failure"), OnSave = _ => saves++ };
        using var manager = Manager(dispatcher, store, root);
        var result = await Reset(dispatcher, manager);
        Assert.True(result == ResetDownloadsResult.Failed && File.Exists(file),
            $"result={result}; file exists={File.Exists(file)}; save calls={saves}");
    }

    [Fact]
    public void C7VolumeRootProcessMustPreventReplacement()
    {
        var exited = UpdaterRuntime.WaitForRavenExit(@"C:\", TimeSpan.Zero,
            () => [@"C:\Raven.exe"], () => { });
        Assert.False(exited);
    }

    [Fact]
    public void C7CopyOnlyChildMustRefuseWhenTargetProcessIsRunning()
    {
        var workspace = Directory.CreateDirectory(PathAt(Guid.NewGuid().ToString("N"))).FullName;
        var source = Directory.CreateDirectory(Path.Combine(workspace, "extract")).FullName;
        var target = Directory.CreateDirectory(PathAt("target")).FullName;
        File.WriteAllText(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(workspace, "lease"), "");
        File.WriteAllText(Path.Combine(source, "Raven.exe"), "new");
        File.WriteAllText(Path.Combine(source, "Raven.Updater.exe"), "helper");
        File.WriteAllText(Path.Combine(source, SelfUpdateFiles.ManifestName), "Raven.exe\nRaven.Updater.exe\n");
        var executable = Path.Combine(target, "Raven.exe");
        File.WriteAllText(executable, "old");
        var runtime = new RunningTargetRuntime();
        var options = new UpdateOptions(123, source, target, executable, workspace, PathAt("failure.txt"), CopyOnly: true);
        var error = Record.Exception(() => new Raven.Updater.Updater(options, runtime, _ => { }).Run());
        Assert.True(File.ReadAllText(executable) == "old",
            $"target={File.ReadAllText(executable)}; process checks={runtime.ProcessChecks}; error={error?.GetType().Name ?? "none"}");
    }

    private sealed class RunningTargetRuntime : IUpdaterRuntime
    {
        public bool IsPrivileged => false;
        public void ValidateTarget(UpdateOptions options) { }
        public IDisposable OpenMaintenanceSignal() => new MemoryStream();
        public IUpdatePayload OpenPayload(UpdateOptions options) => throw new InvalidOperationException("not used");
        public int ProcessChecks { get; private set; }
        public IDisposable AcquireInterlock() => new Nothing();
        public bool WaitForRavenExit(UpdateOptions options, TimeSpan timeout) { ProcessChecks++; return false; }
        public bool IsTargetWritable(string directory) => true;
        public int RunElevatedCopy(UpdateOptions options) => throw new InvalidOperationException("not used");
        public void Relaunch(UpdateOptions options) => throw new InvalidOperationException("not used");
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C8RecoveryMarkerMustProtectWorkspace(bool appearsDuringWait)
    {
        var workspace = Directory.CreateDirectory(PathAt(Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(workspace, "completed"), "");
        var backup = Path.Combine(workspace, "backup.bin");
        File.WriteAllText(backup, "recoverable original");
        if (!appearsDuringWait) File.WriteAllText(Path.Combine(workspace, "recovery-required"), "protect");
        var lease = new FileStream(Path.Combine(workspace, "lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var cleanup = new SelfUpdateFiles().CleanupWorkspacesAsync(_root, TestContext.Current.CancellationToken);
            if (appearsDuringWait)
            {
                Assert.False(cleanup.IsCompleted);
                File.WriteAllText(Path.Combine(workspace, "recovery-required"), "protect");
            }
            lease.Dispose();
            await cleanup;
            Assert.True(File.Exists(backup), "cleanup deleted backup after recovery protection appeared");
        }
        finally { lease.Dispose(); }
    }

    [Fact]
    public async Task C9MissingExecutableThenCorrectedPackageMustAllowRetry()
    {
        var target = Directory.CreateDirectory(PathAt("apps")).FullName;
        string Package(string filename, string exe)
        {
            var file = PathAt(filename);
            using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry("AppxManifest.xml").Open()))
                writer.Write("<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">"
                    + "<Identity Name=\"Contoso.App\" Publisher=\"CN=Contoso\" Version=\"1.0.0.0\" />"
                    + "<Properties><DisplayName>Contoso App</DisplayName></Properties>"
                    + "<Applications><Application Id=\"App\" Executable=\"App.exe\" /></Applications></Package>");
            using (var writer = new StreamWriter(zip.CreateEntry(exe).Open())) writer.Write("not executed");
            return file;
        }
        var bad = Package("bad.msix", "Other.exe");
        var good = Package("good.msix", "App.exe");
        var first = await Assert.ThrowsAsync<CustomInstallException>(() =>
            CustomAppInstall.RunAsync(bad, target, false, true, "x64", PathAt("work"), null));
        Assert.Equal(CustomInstallError.ExecutableNotFound, first.Reason);
        var retryError = await Record.ExceptionAsync(() =>
            CustomAppInstall.RunAsync(good, target, false, true, "x64", PathAt("work"), null));
        Assert.Null(retryError);
    }

    [Fact]
    public async Task C10LeaseSetupFailureMustPublishFinalSessionState()
    {
        using var h = new Harness();
        var dispatcher = new TestUiDispatcher();
        using var manager = Manager(dispatcher, new MemoryDownloadListStore(), PathAt("downloads"));
        var blocked = PathAt("data-is-a-file");
        File.WriteAllText(blocked, "cannot create a directory here");
        using var batch = new BatchUpdateService(h.Runner, manager, NullLogger<BatchUpdateService>.Instance, dispatcher,
            new UpdateSessionLock(new RavenPaths(blocked, _root), TimeProvider.System));
        var states = new List<bool>();
        batch.SessionChanged += (_, _) => states.Add(batch.IsUpdating);
        Task task = null!;
        dispatcher.Execute(() => task = batch.UpdateAppsAsync(
            [new UpdateItem(TestLocalizer.Instance) { ProductId = Harness.ProductId }], CancellationToken.None, _ => { }, Market.US, Lang.en));
        var error = await Record.ExceptionAsync(() => task);
        dispatcher.Drain();
        Assert.IsAssignableFrom<IOException>(error);
        Assert.False(batch.IsUpdating);
        Assert.True(states.LastOrDefault() == false && states.Count >= 2,
            $"published states=[{string.Join(",", states)}]; current IsUpdating={batch.IsUpdating}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C11UnusableCatalogVersionMustReportCheckFailed(bool emptyPackages)
    {
        var lookup = new FakeVersionLookup();
        var detector = new UpdateDetector(lookup, new FixedArchitecture("x64"), new FakeRegistrationState());
        var package = UpdateDetectorTests.Catalog("2.0.0.0");
        // Init-only metadata is constructed with a normal catalog object, then set to the nullable
        // value accepted by the dependency parser. Reflection changes fixture data, not product code.
        typeof(DCATPackage).GetProperty(nameof(DCATPackage.AppVersion))!.SetValue(package, null);
        var result = await detector.CheckAsync("9NTEST",
            new InstalledPackage("Contoso.App_8wekyb3d8bbwe", "Contoso", new Version(1, 0, 0, 0), "x64"),
            emptyPackages ? [] : [package], Market.US, Lang.en, TestContext.Current.CancellationToken);
        Assert.Equal(UpdateState.CheckFailed, result.State);
    }

    [Fact]
    public void C12ActualUnregisteredOutcomeMustRemainDeferred() =>
        Assert.Equal(InstallOutcome.RegistrationDeferred, MsixPackageInstaller.ToOutcome(isRegistered: false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C13LaterResetFailureMustBeContainedAndReported(bool failRestart)
    {
        var dispatcher = new TestUiDispatcher();
        using var manager = Manager(dispatcher, new MemoryDownloadListStore(), PathAt("downloads"));
        var preferences = new Preferences { ThrowAt = failRestart ? "restart" : "theme" };
        var dialogs = new Dialogs();
        var model = Storage(manager, preferences, dialogs);
        Task task = null!;
        dispatcher.Execute(() => task = model.ResetAppCommand.ExecuteAsync(null));
        var error = await Record.ExceptionAsync(() => task);
        Assert.True(error is null && dialogs.Messages.Count > 0,
            $"escaped={error?.GetType().Name ?? "none"}; messages={dialogs.Messages.Count}; calls={string.Join(",", preferences.Calls)}");
    }

    [Fact]
    public async Task C16ResetPreferenceIntervalMustKeepNewJobAdmissionReserved()
    {
        var dispatcher = new TestUiDispatcher();
        using var manager = Manager(dispatcher, new MemoryDownloadListStore(), PathAt("downloads"));
        var preferences = new Preferences { ThemeGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var model = Storage(manager, preferences, new Dialogs());
        Task reset = null!;
        dispatcher.Execute(() => reset = model.ResetAppCommand.ExecuteAsync(null));
        await preferences.ThemeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();
        var admitted = manager.TryBeginJob(new("new-job", InstallerType.Packaged, Market.US, Lang.en), cancel);
        preferences.ThemeGate.SetResult();
        await reset;
        if (admitted is not null) manager.EndJob("new-job", cancel);
        Assert.Null(admitted);
    }

    private StorageSettingsViewModel Storage(DownloadManagerService manager, Preferences preferences, Dialogs dialogs) =>
        new(preferences, preferences, preferences, preferences, new FakeSchtasks().CreateService(new MemorySettingsStore()),
            manager, dialogs, TestLocalizer.Instance, preferences,
            new RavenPaths(PathAt("data"), PathAt("temp")), new ShellLauncher(NullLogger<ShellLauncher>.Instance),
            NullLogger<StorageSettingsViewModel>.Instance);

    private sealed class Preferences : IThemeSelectorService, ILocaleService, IArchitectureSelectorService, IProxyService, IAppLifetime
    {
        public List<string> Calls { get; } = [];
        public string? ThrowAt { get; init; }
        public TaskCompletionSource? ThemeGate { get; init; }
        public TaskCompletionSource ThemeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AppTheme Theme => AppTheme.Default;
        public Market Market => Market.US;
        public Lang Language => Lang.en;
        public Lang StartupLanguage => Lang.en;
        public StoreRing Ring => StoreRing.Retail;
        public string SelectedArchRid => "x64";
        public StoreEdgeFDArch SelectedStoreEdgeArchitecture => StoreEdgeFDArch.X64;
        public event EventHandler? LocaleChanged { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetRequestedThemeAsync() => Task.CompletedTask;
        public Task SetThemeAsync(AppTheme theme) { ThemeEntered.TrySetResult(); return Record("theme"); }
        public Task SetMarketAsync(Market market) => Task.CompletedTask;
        public Task SetLanguageAsync(Lang language) => Task.CompletedTask;
        public Task SetRingAsync(StoreRing ring) => Task.CompletedTask;
        Task ILocaleService.ResetToDefaultAsync() => Record("locale");
        Task IArchitectureSelectorService.ResetToDefaultAsync() => Record("architecture");
        public ProxyConfig Current => new(ProxyMode.System);
        public Task SetAsync(ProxyConfig config) => Task.CompletedTask;
        Task IProxyService.ResetToDefaultAsync() => Record("proxy");
        public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) => Task.CompletedTask;
        public Task ExitAsync() => Record("exit");
        public Task RestartAsync() => Record("restart");
        private Task Record(string call)
        {
            Calls.Add(call);
            return ThrowAt == call ? Task.FromException(new IOException("injected " + call + " failure"))
                : call == "theme" && ThemeGate is not null ? ThemeGate.Task : Task.CompletedTask;
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public List<string> Messages { get; } = [];
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task CheckForAppUpdatesOnStartupAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<Raven.Models.VersionChoice> choices, PackageVersionTarget? selected) =>
            Task.FromResult<PackageVersionTarget?>(null);
        public Task ShowMessageAsync(string title, string message) { Messages.Add(title + ": " + message); return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false) => Task.FromResult(true);
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current) => Task.FromResult<PackageInstallOptions?>(null);
        public Task<bool> AskDownloadRetryAsync(Exception error) => Task.FromResult(false);
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
    }

    [Fact]
    public async Task N2RawNullSettingMustReturnTypedDefault()
    {
        var file = PathAt("LocalSettings.json");
        File.WriteAllText(file, "{\"" + RavenSettings.Theme.Key + "\":null}");
        var error = await Record.ExceptionAsync(async () => await new SettingsStore(file).GetAsync(RavenSettings.Theme));
        Assert.Null(error);
    }

    [Fact]
    public void N6QuotedIconPathWithCommaMustPreserveExecutable() =>
        Assert.Equal(@"C:\App, Inc\app.exe", Win32AppDiscovery.CleanExePath("\"C:\\App, Inc\\app.exe\",0"));

    [Fact]
    public void N9PackageNameArchitectureComponentMustWinOverIdentitySubstring() =>
        Assert.Equal("x86", ArchSelection.ParseArchString("Contoso.Arm64Tools_1.0.0.0_x86__publisher.appx", true));

    [Fact]
    public async Task C15OldCompletionMustNotClearReadmittedRetry()
    {
        using var h = new Harness();
        using var dispatcher = new BatchCompletionDispatcher(() => h.Resolver.LastToken);
        using var manager = Manager(dispatcher, new MemoryDownloadListStore(), PathAt("downloads"));
        using var service = new BatchUpdateService(h.Runner, manager, NullLogger<BatchUpdateService>.Instance, dispatcher,
            new UpdateSessionLock(new RavenPaths(_root, _root), TimeProvider.System));
        var model = new UpdatesViewModel(null!, new TestLocale(), null!, service, manager, dispatcher,
            NullLogger<UpdatesViewModel>.Instance, TestLocalizer.Instance);
        var row = new UpdateItem(TestLocalizer.Instance) { ProductId = Harness.ProductId, Title = "Contoso", IsSelected = true };
        model.AvailableUpdates.Add(row);
        var completed = typeof(UpdatesViewModel).GetMethod("OnUpdateItemCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<UpdateItem>>(model);
        h.Resolver.Reason = DownloadUrlFailureReason.StoreQueryFailed;
        Task first = null!;
        dispatcher.Inner.Execute(() => first = service.UpdateAppsAsync([row], CancellationToken.None, completed, Market.US, Lang.en));
        Task? second = null;
        using var nextGate = new ManualResetEventSlim();
        var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await dispatcher.CompletionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispatcher.Inner.Drain(); // Terminal Failed has applied; old completion is not enqueued.
            Assert.Equal(DownloadStatus.Failed, row.Status);
            Assert.True(row.IsCheckboxEnabled);
            row.IsSelected = true;
            h.Resolver.Reason = null;
            h.Resolver.OnResolve = () => { nextEntered.TrySetResult(); nextGate.Wait(TestContext.Current.CancellationToken); };
            dispatcher.Inner.Execute(() => second = service.UpdateAppsAsync([row], CancellationToken.None, completed, Market.US, Lang.en));
            await nextEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispatcher.Inner.Drain();
            Assert.NotNull(row.Job); // New attempt subscribed and remains resolving.
            dispatcher.ReleaseCompletion.Set();
            await first;
            dispatcher.Inner.Drain();
            Assert.True(row.Job is not null && row.Status == DownloadStatus.Pending,
                $"new retry after old completion: Job present={row.Job is not null}; row status={row.Status}; authoritative active={manager.GetDownload(row.ProductId)?.IsActive}");
        }
        finally
        {
            dispatcher.ReleaseCompletion.Set();
            nextGate.Set();
            await first;
            if (second is not null) await second;
            dispatcher.Inner.Drain();
        }
    }
}
