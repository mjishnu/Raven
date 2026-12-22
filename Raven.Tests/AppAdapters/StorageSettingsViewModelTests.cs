using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;
using Raven.Tests.AutoUpdate;
using Raven.Tests.Settings;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class StorageSettingsViewModelTests : IDisposable
{
    private sealed class Preferences : IThemeSelectorService, ILocaleService, IArchitectureSelectorService, IProxyService, IAppLifetime
    {
        public List<string> Calls { get; } = [];
        public string? ThrowAt { get; set; }
        public TaskCompletionSource? Gate { get; set; }
        public string GateAt { get; set; } = "theme";
        public Action? OnRestart { get; set; }
        public AppTheme Theme { get; private set; } = AppTheme.Dark;
        public Market Market { get; private set; } = Market.GB;
        public Lang Language { get; private set; } = Lang.fr;
        public Lang StartupLanguage => Lang.en;
        public StoreRing Ring { get; private set; } = StoreRing.Fast;
        public string SelectedArchRid => "x64";
        public StoreEdgeFDArch SelectedStoreEdgeArchitecture { get; private set; } = StoreEdgeFDArch.X86;
        public event EventHandler? LocaleChanged { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetRequestedThemeAsync() => Task.CompletedTask;
        public Task SetThemeAsync(AppTheme theme) => Record("theme", () => Theme = theme);
        public Task SetMarketAsync(Market market) => Record("market", () => Market = market);
        public Task SetLanguageAsync(Lang language) => Record("language", () => Language = language);
        public Task SetRingAsync(StoreRing ring) => Record("ring", () => Ring = ring);
        Task ILocaleService.ResetToDefaultAsync() => Record("locale", () => { Market = Market.US; Language = Lang.en; Ring = StoreRing.Retail; });
        Task IArchitectureSelectorService.ResetToDefaultAsync() => Record("architecture", () => SelectedStoreEdgeArchitecture = StoreEdgeFDArch.X64);
        public ProxyConfig Current { get; private set; } = new(ProxyMode.Custom, "http://saved.proxy:8080");
        public Task SetAsync(ProxyConfig config) => Record("save-proxy", () => Current = config);
        Task IProxyService.ResetToDefaultAsync() => Record("proxy", () => Current = new(ProxyMode.System));
        public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) => Record("save-architecture", () => SelectedStoreEdgeArchitecture = architecture);
        public Task ExitAsync() => Record("exit");
        public Task RestartAsync() { OnRestart?.Invoke(); return Record("restart"); }
        private async Task Record(string call, Action? apply = null)
        {
            Calls.Add(call);
            if (ThrowAt == call) throw new IOException(call);
            if (call == GateAt && Gate is not null) await Gate.Task;
            apply?.Invoke();
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public List<string> Messages { get; } = [];
        public TaskCompletionSource<bool>? DeveloperModeGate { get; set; }
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task CheckForAppUpdatesOnStartupAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<Raven.Models.VersionChoice> choices, PackageVersionTarget? selected) =>
            Task.FromResult<PackageVersionTarget?>(null);
        public Task ShowMessageAsync(string title, string message) { Messages.Add($"{title}: {message}"); return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false) =>
            title == "DeveloperMode_DisabledTitle" && DeveloperModeGate is not null ? DeveloperModeGate.Task : Task.FromResult(true);
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current) =>
            Task.FromResult<PackageInstallOptions?>(null);
        public Task<bool> AskDownloadRetryAsync(Exception error) => Task.FromResult(false);
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
        public bool StopWork { get; set; } = true;
        public Task<CloseChoice> AskCloseWhileBusyAsync() => Task.FromResult(CloseChoice.Stay);
        public Task<bool> ConfirmStopWorkAsync() => Task.FromResult(StopWork);
    }

    private readonly TestUiDispatcher _dispatcher = new();
    private readonly Preferences _preferences = new();
    private readonly Dialogs _dialogs = new();
    private readonly FakeSchtasks _schtasks = new();
    private readonly MemorySettingsStore _settings = new();
    private readonly AutoUpdateService _autoUpdate;
    private readonly NotificationSettingsService _notifications;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-settings-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadItem _item;
    private readonly DownloadManagerService _downloads;
    private readonly StorageSettingsViewModel _model;

    public StorageSettingsViewModelTests()
    {
        var folder = Path.Combine(_root, "Downloads", "a");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.msix"), "package");
        _item = new DownloadItem(TestLocalizer.Instance) { ProductId = "a", Title = "a", DownloadPath = folder, Status = DownloadStatus.Completed };
        _downloads = new(_dispatcher, new MemoryDownloadListStore(_item),
            Options.Create(new PackageDownloaderOptions { DownloadsRoot = Path.Combine(_root, "Downloads") }),
            NullLogger<DownloadManagerService>.Instance, TimeProvider.System, TestLocalizer.Instance);
        _autoUpdate = _schtasks.CreateService(_settings);
        _notifications = new(_settings);
        _model = new(_preferences, _preferences, _preferences, _preferences, _autoUpdate, _notifications, _downloads, _dialogs, TestLocalizer.Instance, _preferences,
            new RavenPaths(Path.Combine(_root, "Data"), Path.Combine(_root, "Temp")),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), NullLogger<StorageSettingsViewModel>.Instance);
    }

    public void Dispose()
    {
        _downloads.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private async Task ResetAsync()
    {
        Task reset = null!;
        _dispatcher.Execute(() => reset = _model.ResetAppCommand.ExecuteAsync(null));
        await reset;
    }

    [Fact]
    public async Task ResetWhileAJobIsQueued_ExplainsAndChangesNothing()
    {
        using var cts = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(new("a", InstallerType.Packaged, Market.US, Lang.en), cts));

        await ResetAsync();

        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetBusyContent"], _dialogs.Messages);
        Assert.Empty(_preferences.Calls);
        Assert.True(File.Exists(Path.Combine(_item.DownloadPath!, "package.msix")));
    }

    [Fact]
    public async Task Reset_KeepingRunningWork_ChangesNothing()
    {
        _dialogs.StopWork = false;

        await ResetAsync();

        Assert.Empty(_dialogs.Messages);
        Assert.Empty(_preferences.Calls);
        Assert.True(File.Exists(Path.Combine(_item.DownloadPath!, "package.msix")));
    }

    [Fact]
    public async Task FailedCleanup_ExplainsAndKeepsPreferences()
    {
        // Block deletion while allowing unrelated readers to coexist with the fixture.
        using (new FileStream(Path.Combine(_item.DownloadPath!, "package.msix"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await ResetAsync();

        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetFailedContent"], _dialogs.Messages);
        Assert.Empty(_preferences.Calls);
        Assert.NotNull(_downloads.GetDownload("a"));
    }

    private sealed class SuspendedInstaller : IPackageInstaller
    {
        public TaskCompletionSource<InstallOutcome> Completion { get; } = new();
        public Task<InstallOutcome> InstallAsync(string mainPackagePath, IReadOnlyList<string> dependencyPaths,
            IProgress<int> progress, PackageInstallOptions options, CancellationToken cancellationToken) => Completion.Task;
        public Task<System.Version?> GetInstalledVersionAsync(string? family, CancellationToken cancellationToken) => Task.FromResult<System.Version?>(null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingLocalCommand_RefusesResetBeforePreferencesAndRestart(bool loose)
    {
        var installer = new SuspendedInstaller();
        _dialogs.DeveloperModeGate = new TaskCompletionSource<bool>();
        var model = new InstallationsViewModel(_downloads, installer, null!, _preferences,
            new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => 0, 19041),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), _dialogs, NullLogger<InstallationsViewModel>.Instance);
        model.SelectPackage("local.msix");
        model.AdvancedInstallEnabled = loose;
        var installation = model.InstallCommand.ExecuteAsync(null);
        Assert.False(installation.IsCompleted);
        await ResetAsync();
        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetBusyContent"], _dialogs.Messages);
        Assert.Empty(_preferences.Calls);
        Assert.True(File.Exists(Path.Combine(_item.DownloadPath!, "package.msix")));
        if (loose) _dialogs.DeveloperModeGate.SetResult(false);
        else installer.Completion.SetResult(InstallOutcome.Registered);
        await installation;
        await ResetAsync();
        Assert.Equal(["theme", "locale", "architecture", "proxy", "restart"], _preferences.Calls);
    }

    [Fact]
    public async Task StoreRelaunchFailure_ShowsManualRestartFeedback()
    {
        _preferences.ThrowAt = "restart";
        var model = new StoreSettingsViewModel(_preferences, _preferences, _dialogs, NullLogger<StoreSettingsViewModel>.Instance);
        await model.RelaunchCommand.ExecuteAsync(null);
        Assert.Equal(["Settings_RestartErrorTitle: Settings_RestartFailedContent"], _dialogs.Messages);
    }

    [Fact]
    public async Task StoreRelaunch_KeepingRunningWork_DoesNotRestart()
    {
        _dialogs.StopWork = false;
        var model = new StoreSettingsViewModel(_preferences, _preferences, _dialogs, NullLogger<StoreSettingsViewModel>.Instance);
        await model.RelaunchCommand.ExecuteAsync(null);
        Assert.DoesNotContain("restart", _preferences.Calls);
        Assert.Empty(_dialogs.Messages);
    }

    [Theory]
    [InlineData("theme", "Settings_ResetPartialFailedContent")]
    [InlineData("locale", "Settings_ResetPartialFailedContent")]
    [InlineData("architecture", "Settings_ResetPartialFailedContent")]
    [InlineData("proxy", "Settings_ResetPartialFailedContent")]
    [InlineData("restart", "Settings_ResetRestartFailedContent")]
    public async Task FailedPreferenceOrRestart_ReportsAndReleasesAdmission(string operation, string feedback)
    {
        _preferences.ThrowAt = operation;
        await ResetAsync();
        Assert.Equal([$"Settings_ResetErrorTitle: {feedback}"], _dialogs.Messages);
        if (operation != "restart") Assert.DoesNotContain("restart", _preferences.Calls);
        using var local = _downloads.TryBeginLocalInstall();
        Assert.NotNull(local);
        using var cts = new CancellationTokenSource();
        Assert.NotNull(_downloads.TryBeginJob(new("next", InstallerType.Packaged, Market.US, Lang.en), cts));
        _downloads.EndJob("next", cts);
    }

    [Theory]
    [InlineData("theme")]
    [InlineData("locale")]
    [InlineData("architecture")]
    [InlineData("proxy")]
    [InlineData("restart")]
    public async Task PendingResetContinuation_RefusesLocalAdmissionAndConcurrentReset(string operation)
    {
        _preferences.Gate = new TaskCompletionSource();
        _preferences.GateAt = operation;
        var reset = ResetAsync();
        Assert.False(reset.IsCompleted);
        Assert.Null(_downloads.TryBeginLocalInstall());
        Assert.Equal(ResetDownloadsResult.Busy, await _downloads.ResetAllDownloadsAsync());
        _preferences.Gate.SetResult();
        await reset;
        using var admitted = _downloads.TryBeginLocalInstall();
        Assert.NotNull(admitted);
    }

    private sealed class FakeInstalledPackages : IInstalledPackages
    {
        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledPackage>>([]);
        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            Task.FromResult<InstalledPackage?>(null);
    }

    private sealed class MemoryHistoryStore : IPersistentListStore<AutoUpdateRunSummary>
    {
        public Task<List<AutoUpdateRunSummary>> LoadAsync() => Task.FromResult<List<AutoUpdateRunSummary>>([]);
        public Task SaveAsync(List<AutoUpdateRunSummary> items) => Task.CompletedTask;
    }

    private SettingsViewModel CreatePage() => new(
        new AppearanceSettingsViewModel(_preferences, NullLogger<AppearanceSettingsViewModel>.Instance),
        new StoreSettingsViewModel(_preferences, _preferences, _dialogs, NullLogger<StoreSettingsViewModel>.Instance),
        new AutoUpdateSettingsViewModel(_autoUpdate, new FakeInstalledPackages(), () => new MemoryHistoryStore(),
            TestLocalizer.Instance, NullLogger<AutoUpdateSettingsViewModel>.Instance),
        new NotificationSettingsViewModel(_notifications, NullLogger<NotificationSettingsViewModel>.Instance),
        new ProxySettingsViewModel(_preferences, TestLocalizer.Instance, NullLogger<ProxySettingsViewModel>.Instance),
        new ArchitectureSettingsViewModel(_preferences, NullLogger<ArchitectureSettingsViewModel>.Instance),
        _model, _dialogs, NullLogger<SettingsViewModel>.Instance);

    [Fact]
    public async Task Reset_BlocksAppPageAutoUpdateEditsUntilTheRestartHandoffFinishes()
    {
        var page = CreatePage();
        var restarting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preferences.GateAt = "restart";
        _preferences.Gate = new TaskCompletionSource();
        _preferences.OnRestart = () => restarting.SetResult();
        var reset = ResetAsync();
        await restarting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        try
        {
            await page.AutoUpdate.SetAppEnabledAsync("Contoso_family", true);
            Assert.False(_autoUpdate.Current.Enabled);
        }
        finally { _preferences.Gate.SetResult(); }
        await reset;
        await page.AutoUpdate.SetAppEnabledAsync("Contoso_family", true);
        Assert.True(_autoUpdate.Current.Enabled);
    }

    [Fact]
    public async Task RevisitingSettings_DrainsPreviousVisitSavesAndDiscardsUnsavedDrafts()
    {
        var page = CreatePage();
        _preferences.GateAt = "save-proxy";
        _preferences.Gate = new TaskCompletionSource();
        page.Proxy.SelectedModeIndex = (int)ProxyMode.None;
        page.Proxy.Host = "unsaved-draft";

        var load = page.LoadCommand.ExecuteAsync(null);
        try
        {
            Assert.False(load.IsCompleted);
        }
        finally { _preferences.Gate.SetResult(); }
        await load;

        Assert.Equal((int)ProxyMode.None, page.Proxy.SelectedModeIndex);
        Assert.Equal("saved.proxy", page.Proxy.Host);
        Assert.Equal(["save-proxy"], _preferences.Calls);
    }

    [Fact]
    public async Task RevisitingSettingsDuringReset_WaitsForResetAndShowsFinalPreferences()
    {
        var page = CreatePage();
        _preferences.GateAt = "locale";
        _preferences.Gate = new TaskCompletionSource();
        var reset = ResetAsync();
        var load = page.LoadCommand.ExecuteAsync(null);
        try { Assert.False(load.IsCompleted); }
        finally { _preferences.Gate.SetResult(); }
        await Task.WhenAll(reset, load);

        AssertResetPreferencesAreShown(page);
    }

    private static void AssertResetPreferencesAreShown(SettingsViewModel page)
    {
        Assert.Equal(AppTheme.Default, page.Appearance.Theme);
        Assert.Equal("United States", page.Store.AllMarketNames[page.Store.SelectedMarketIndex]);
        Assert.Equal("English", page.Store.AllLanguageNames[page.Store.SelectedLanguageIndex]);
        Assert.False(page.Store.ShowRelaunchPrompt);
        Assert.Equal("X64", page.Architecture.AllArchitectureNames[page.Architecture.SelectedArchitectureIndex]);
        Assert.Equal((int)ProxyMode.System, page.Proxy.SelectedModeIndex);
        Assert.Empty(page.Proxy.Host);
        Assert.False(page.AutoUpdate.IsEnabled);
        Assert.Equal(1, page.AutoUpdate.SelectedIntervalIndex);
        Assert.True(page.AutoUpdate.SkipOnMeteredConnection);
        Assert.True(page.AutoUpdate.SkipOnBatterySaver);
        Assert.True(page.Notifications.AppInstalls);
        Assert.True(page.Notifications.AutomaticUpdates);
    }

    [Fact]
    public async Task Reset_RefreshesEverySectionBeforeRestartWithoutSavingDisplayedValues()
    {
        await _notifications.UpdateAsync(_ => new() { AppInstalls = false, AutomaticUpdates = false });
        await _autoUpdate.UpdateAsync(s => s with
        {
            Enabled = true, Interval = AutoUpdateInterval.Weekly,
            SkipOnMeteredConnection = false, SkipOnBatterySaver = false,
        });
        var page = CreatePage();
        _preferences.OnRestart = () => AssertResetPreferencesAreShown(page);

        await ResetAsync();

        Assert.Empty(_dialogs.Messages);
        AssertResetPreferencesAreShown(page);
        Assert.Equal(["theme", "locale", "architecture", "proxy", "restart"], _preferences.Calls);
        Assert.Equal(["/Create", "/Delete"], _schtasks.Calls.Select(call => call[0]).Where(command => command != "/Query"));
    }

    [Fact]
    public async Task Reset_WaitsForQueuedProxySavesBeforeResettingPreferences()
    {
        var page = CreatePage();
        _preferences.GateAt = "save-proxy";
        _preferences.Gate = new TaskCompletionSource();
        page.Proxy.SelectedModeIndex = (int)ProxyMode.None;
        page.Proxy.SelectedModeIndex = (int)ProxyMode.System;

        var reset = ResetAsync();
        try
        {
            Assert.False(reset.IsCompleted);
            Assert.Equal(["save-proxy"], _preferences.Calls);
        }
        finally
        {
            _preferences.Gate.SetResult();
        }
        await reset;
        await page.Proxy.PendingSave;

        AssertResetPreferencesAreShown(page);
        Assert.Equal(["save-proxy", "save-proxy", "theme", "locale", "architecture", "proxy", "restart"], _preferences.Calls);
    }

    [Fact]
    public async Task PartialResetFailure_ShowsWhatWasSavedWithoutApplyingUntouchedSettings()
    {
        await _autoUpdate.UpdateAsync(s => s with { Enabled = true, Interval = AutoUpdateInterval.Weekly });
        var page = CreatePage();
        _preferences.ThrowAt = "proxy";

        await ResetAsync();

        Assert.Equal(AppTheme.Default, page.Appearance.Theme);
        Assert.Equal("United States", page.Store.AllMarketNames[page.Store.SelectedMarketIndex]);
        Assert.Equal("English", page.Store.AllLanguageNames[page.Store.SelectedLanguageIndex]);
        Assert.False(page.Store.ShowRelaunchPrompt);
        Assert.Equal("X64", page.Architecture.AllArchitectureNames[page.Architecture.SelectedArchitectureIndex]);
        Assert.Equal((int)ProxyMode.Custom, page.Proxy.SelectedModeIndex);
        Assert.Equal("saved.proxy", page.Proxy.Host);
        Assert.True(page.AutoUpdate.IsEnabled);
        Assert.Equal(2, page.AutoUpdate.SelectedIntervalIndex);
        Assert.Equal(["theme", "locale", "architecture", "proxy"], _preferences.Calls);
        Assert.Equal(["/Create"], _schtasks.Calls.Select(call => call[0]).Where(command => command != "/Query"));
        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetPartialFailedContent"], _dialogs.Messages);
    }

    [Fact]
    public async Task RestartFailure_ShowsResetPreferencesAndExplainsManualRestart()
    {
        await _autoUpdate.UpdateAsync(s => s with { Enabled = true });
        var page = CreatePage();
        _preferences.ThrowAt = "restart";

        await ResetAsync();

        AssertResetPreferencesAreShown(page);
        Assert.Equal(["theme", "locale", "architecture", "proxy", "restart"], _preferences.Calls);
        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetRestartFailedContent"], _dialogs.Messages);
    }

    [Fact]
    public async Task SuccessfulReset_RestoresPreferencesThenRestarts()
    {
        await ResetAsync();

        Assert.Empty(_dialogs.Messages);
        Assert.Equal(["theme", "locale", "architecture", "proxy", "restart"], _preferences.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "Downloads")));
    }

    [Fact]
    public async Task Reset_TurnsOffAutomaticUpdatesAndDeletesTheTask()
    {
        await _autoUpdate.UpdateAsync(s => s with { Enabled = true, ExcludedPackageFamilies = ["Contoso.App_8wekyb3d8bbwe"] });
        var deletedBeforeRestart = false;
        _preferences.OnRestart = () => deletedBeforeRestart = _schtasks.Calls.Any(call => call[0] == "/Delete");

        await ResetAsync();

        var saved = await _settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.False(saved.Enabled);
        Assert.Empty(saved.ExcludedPackageFamilies);
        Assert.Contains(_schtasks.Calls, call => call[0] == "/Delete");
        Assert.True(deletedBeforeRestart);
        Assert.Contains("restart", _preferences.Calls);
    }
}
