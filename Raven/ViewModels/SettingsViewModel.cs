using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.ViewModels;

public sealed partial class SettingsViewModel
{
    private readonly IDialogService _dialogs;
    private readonly ILogger<SettingsViewModel> _logger;

    public SettingsViewModel(
        AppearanceSettingsViewModel appearance,
        StoreSettingsViewModel store,
        AutoUpdateSettingsViewModel autoUpdate,
        NotificationSettingsViewModel notifications,
        ProxySettingsViewModel proxy,
        ArchitectureSettingsViewModel architecture,
        StorageSettingsViewModel storage,
        IDialogService dialogs,
        ILogger<SettingsViewModel> logger)
    {
        Appearance = appearance;
        Store = store;
        AutoUpdate = autoUpdate;
        Notifications = notifications;
        Proxy = proxy;
        Architecture = architecture;
        Storage = storage;
        _dialogs = dialogs;
        _logger = logger;
        storage.PreparingReset += WaitForPendingSavesAsync;
        storage.RefreshRequested += (_, _) => RefreshSections();
        storage.ResetAppCommand.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(storage.ResetAppCommand.IsRunning))
                autoUpdate.SetResetting(storage.ResetAppCommand.IsRunning);
        };
    }

    public AppearanceSettingsViewModel Appearance { get; }
    public StoreSettingsViewModel Store { get; }
    public AutoUpdateSettingsViewModel AutoUpdate { get; }
    public NotificationSettingsViewModel Notifications { get; }
    public ProxySettingsViewModel Proxy { get; }
    public ArchitectureSettingsViewModel Architecture { get; }
    public StorageSettingsViewModel Storage { get; }
    public string VersionDescription { get; } = GetVersionDescription();

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (Storage.ResetAppCommand.ExecutionTask is { IsCompleted: false } reset)
            await reset;
        await WaitForPendingSavesAsync();
        RefreshSections();
        await AutoUpdate.LoadCommand.ExecuteAsync(null);
    }

    internal Task[] PendingSaves =>
    [
        Appearance.SwitchThemeCommand.ExecutionTask ?? Task.CompletedTask,
        Store.PendingSave, AutoUpdate.PendingSave, Notifications.PendingSave, Proxy.PendingSave, Architecture.PendingSave,
    ];

    private async Task WaitForPendingSavesAsync()
    {
        Task[] pending;
        do
        {
            pending = PendingSaves;
            await Task.WhenAll(pending);
        }
        while (!pending.SequenceEqual(PendingSaves));
    }

    private void RefreshSections()
    {
        Action[] refreshers = [Appearance.Refresh, Store.Refresh, AutoUpdate.Refresh, Notifications.Refresh, Proxy.Refresh, Architecture.Refresh];
        foreach (var refresh in refreshers)
        {
            try { refresh(); }
            catch (Exception error) { _logger.LogError(error, "Failed to refresh a settings section after reset"); }
        }
    }

    [RelayCommand]
    private Task ShowLicenseAsync() => _dialogs.ShowLicenseAsync().RunAndLog(_logger, "Show license dialog");

    [RelayCommand]
    private Task CheckForAppUpdatesAsync() => _dialogs.ShowAppUpdatesAsync().RunAndLog(_logger, "Show app update dialog");

    private static string GetVersionDescription()
    {
        var informationalVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;

        // Strip the leading 'v' prefix if present (e.g. "v1.0.0.1-beta" → "1.0.0.1-beta")
        // Also strip build metadata appended by the .NET SDK (e.g. "+ebd1faf..." → drop it)
        var versionText = informationalVersion.StartsWith('v')
            ? informationalVersion[1..]
            : informationalVersion;

        var plusIndex = versionText.IndexOf('+');
        if (plusIndex > 0)
            versionText = versionText[..plusIndex];

        return $"{"AppDisplayName".GetLocalized()} - {versionText}";
    }
}
