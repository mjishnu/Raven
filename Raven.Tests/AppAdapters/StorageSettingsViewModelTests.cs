using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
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
        public AppTheme Theme => AppTheme.Default;
        public Market Market => Market.US;
        public Lang Language => Lang.en;
        public Lang StartupLanguage => Lang.en;
        public string SelectedArchRid => "x64";
        public StoreEdgeFDArch SelectedStoreEdgeArchitecture => StoreEdgeFDArch.X64;
        public event EventHandler? LocaleChanged { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetRequestedThemeAsync() => Task.CompletedTask;
        public Task SetThemeAsync(AppTheme theme) => Record("theme");
        public Task SetMarketAsync(Market market) => Task.CompletedTask;
        public Task SetLanguageAsync(Lang language) => Task.CompletedTask;
        Task ILocaleService.ResetToDefaultAsync() => Record("locale");
        Task IArchitectureSelectorService.ResetToDefaultAsync() => Record("architecture");
        public ProxyConfig Current => new(ProxyMode.System);
        public Task SetAsync(ProxyConfig config) => Task.CompletedTask;
        Task IProxyService.ResetToDefaultAsync() => Record("proxy");
        public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) => Task.CompletedTask;
        public Task ExitAsync() => Record("exit");
        public Task RestartAsync() { OnRestart?.Invoke(); return Record("restart"); }
        private Task Record(string call) { Calls.Add(call); return ThrowAt == call ? Task.FromException(new IOException(call)) : call == GateAt && Gate is not null ? Gate.Task : Task.CompletedTask; }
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
    }

    private readonly TestUiDispatcher _dispatcher = new();
    private readonly Preferences _preferences = new();
    private readonly Dialogs _dialogs = new();
    private readonly FakeSchtasks _schtasks = new();
    private readonly MemorySettingsStore _settings = new();
    private readonly AutoUpdateService _autoUpdate;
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
        _model = new(_preferences, _preferences, _preferences, _preferences, _autoUpdate, _downloads, _dialogs, TestLocalizer.Instance, _preferences,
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
    public async Task FailedCleanup_ExplainsAndKeepsPreferences()
    {
        using (new FileStream(Path.Combine(_item.DownloadPath!, "package.msix"), FileMode.Open, FileAccess.Read, FileShare.None))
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

    [Theory]
    [InlineData("theme")]
    [InlineData("locale")]
    [InlineData("architecture")]
    [InlineData("proxy")]
    [InlineData("restart")]
    public async Task FailedPreferenceOrRestart_ReportsAndReleasesAdmission(string operation)
    {
        _preferences.ThrowAt = operation;
        await ResetAsync();
        Assert.Equal(["Settings_ResetErrorTitle: Settings_ResetFailedContent"], _dialogs.Messages);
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
        _preferences.OnRestart = () => deletedBeforeRestart = _schtasks.Calls[^1][0] == "/Delete";

        await ResetAsync();

        var saved = await _settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.False(saved.Enabled);
        Assert.Empty(saved.ExcludedPackageFamilies);
        Assert.Equal("/Delete", _schtasks.Calls[^1][0]);
        Assert.True(deletedBeforeRestart);
        Assert.Contains("restart", _preferences.Calls);
    }
}
