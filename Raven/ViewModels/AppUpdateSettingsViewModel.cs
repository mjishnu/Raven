using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.ViewModels;

public sealed partial class AppUpdateSettingsViewModel(
    ISettingsStore settings, IDialogService dialogs, ILogger<AppUpdateSettingsViewModel> logger) : ObservableObject
{
    private bool _ready;

    [ObservableProperty]
    public partial bool CheckOnStartup { get; set; } = true;

    public async Task InitializeAsync()
    {
        try { CheckOnStartup = await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup); }
        catch (Exception error) { logger.LogError(error, "Failed to read startup update preference"); }
        _ready = true;
    }

    partial void OnCheckOnStartupChanged(bool value)
    {
        if (_ready)
            _ = settings.SetAsync(RavenSettings.CheckForAppUpdatesOnStartup, value).RunAndLog(logger, "Save startup update preference");
    }

    [RelayCommand]
    private Task CheckForAppUpdatesAsync() => dialogs.ShowAppUpdatesAsync().RunAndLog(logger, "Show app update dialog");
}
