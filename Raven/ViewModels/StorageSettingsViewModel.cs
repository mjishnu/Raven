using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Services;

namespace Raven.ViewModels;

public sealed partial class StorageSettingsViewModel(
    IThemeSelectorService themeSelectorService,
    ILocaleService localeService,
    IArchitectureSelectorService architectureSelectorService,
    DownloadManagerService downloads,
    IDialogService dialogs,
    IAppLifetime lifetime,
    RavenPaths paths,
    ShellLauncher shell,
    ILogger<StorageSettingsViewModel> logger) : ObservableObject
{
    [RelayCommand]
    private async Task ResetAppAsync()
    {
        var confirmed = await dialogs.ConfirmAsync(
            "Settings_ResetDialogTitle".GetLocalized(),
            "Settings_ResetDialogContent".GetLocalized(),
            "Settings_ResetDialogPrimary".GetLocalized(),
            "Settings_ResetDialogCancel".GetLocalized(),
            isDestructive: true
        );
        if (!confirmed)
            return;

        downloads.ResetAllDownloads(deleteFiles: true);

        await themeSelectorService.SetThemeAsync(AppTheme.Default);
        await localeService.ResetToDefaultAsync();
        await architectureSelectorService.ResetToDefaultAsync();

        await lifetime.RestartAsync();
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            shell.Open(paths.EnsureLogDirectory());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to open logs folder");
        }
    }

}
