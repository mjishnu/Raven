using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Models;
using Raven.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class StorageSettingsViewModelTests : IDisposable
{
    private sealed class Preferences : IThemeSelectorService, ILocaleService, IArchitectureSelectorService, IAppLifetime
    {
        public List<string> Calls { get; } = [];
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
        public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) => Task.CompletedTask;
        public Task ExitAsync() => Record("exit");
        public Task RestartAsync() => Record("restart");
        private Task Record(string call) { Calls.Add(call); return Task.CompletedTask; }
    }

    private sealed class Dialogs : IDialogService
    {
        public List<string> Messages { get; } = [];
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task CheckForAppUpdatesOnStartupAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task ShowMessageAsync(string title, string message) { Messages.Add($"{title}: {message}"); return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false) =>
            Task.FromResult(true);
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current) =>
            Task.FromResult<PackageInstallOptions?>(null);
        public Task<bool> AskDownloadRetryAsync(Exception error) => Task.FromResult(false);
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
    }

    private readonly TestUiDispatcher _dispatcher = new();
    private readonly Preferences _preferences = new();
    private readonly Dialogs _dialogs = new();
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
        _model = new(_preferences, _preferences, _preferences, _downloads, _dialogs, TestLocalizer.Instance, _preferences,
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

    [Fact]
    public async Task SuccessfulReset_RestoresPreferencesThenRestarts()
    {
        await ResetAsync();

        Assert.Empty(_dialogs.Messages);
        Assert.Equal(["theme", "locale", "architecture", "restart"], _preferences.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "Downloads")));
    }
}
