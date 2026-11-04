using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Services;

namespace Raven.ViewModels;

public sealed partial class StorageSettingsViewModel(
    IThemeSelectorService themeSelectorService,
    ILocaleService localeService,
    IProxyService proxyService,
    IArchitectureSelectorService architectureSelectorService,
    AutoUpdateService autoUpdate,
    DownloadManagerService downloads,
    IDialogService dialogs,
    ILocalizer localizer,
    IAppLifetime lifetime,
    RavenPaths paths,
    ShellLauncher shell,
    ILogger<StorageSettingsViewModel> logger) : ObservableObject
{
    [RelayCommand]
    private async Task ResetAppAsync()
    {
        var confirmed = await dialogs.ConfirmAsync(
            localizer.Get("Settings_ResetDialogTitle"),
            localizer.Get("Settings_ResetDialogContent"),
            localizer.Get("Settings_ResetDialogPrimary"),
            localizer.Get("Settings_ResetDialogCancel"),
            isDestructive: true
        );
        if (!confirmed)
            return;

        try
        {
            // Keep admission closed until preference writes and the restart handoff finish.
            var result = await downloads.ResetAllDownloadsAsync(async () =>
            {
                await themeSelectorService.SetThemeAsync(AppTheme.Default);
                await localeService.ResetToDefaultAsync();
                await architectureSelectorService.ResetToDefaultAsync();
                await proxyService.ResetToDefaultAsync();
                await autoUpdate.ResetToDefaultAsync();
                await lifetime.RestartAsync();
            });
            if (result == ResetDownloadsResult.Reset)
                return;
            await dialogs.ShowMessageAsync(
                localizer.Get("Settings_ResetErrorTitle"),
                localizer.Get(result == ResetDownloadsResult.Busy ? "Settings_ResetBusyContent" : "Settings_ResetFailedContent"));
        }
        catch (Exception error)
        {
            logger.LogError(error, "Failed to reset the application");
            await dialogs.ShowMessageAsync(localizer.Get("Settings_ResetErrorTitle"), localizer.Get("Settings_ResetFailedContent"));
        }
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
