using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.ViewModels;

public sealed partial class SettingsViewModel(
    AppearanceSettingsViewModel appearance,
    StoreSettingsViewModel store,
    AutoUpdateSettingsViewModel autoUpdate,
    ProxySettingsViewModel proxy,
    ArchitectureSettingsViewModel architecture,
    StorageSettingsViewModel storage,
    IDialogService dialogs,
    ILogger<SettingsViewModel> logger)
{
    public AppearanceSettingsViewModel Appearance { get; } = appearance;
    public StoreSettingsViewModel Store { get; } = store;
    public AutoUpdateSettingsViewModel AutoUpdate { get; } = autoUpdate;
    public ProxySettingsViewModel Proxy { get; } = proxy;
    public ArchitectureSettingsViewModel Architecture { get; } = architecture;
    public StorageSettingsViewModel Storage { get; } = storage;
    public string VersionDescription { get; } = GetVersionDescription();

    [RelayCommand]
    private Task ShowLicenseAsync() => dialogs.ShowLicenseAsync().RunAndLog(logger, "Show license dialog");

    [RelayCommand]
    private Task CheckForAppUpdatesAsync() => dialogs.ShowAppUpdatesAsync().RunAndLog(logger, "Show app update dialog");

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
