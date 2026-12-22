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
    NotificationSettingsService notifications,
    DownloadManagerService downloads,
    IDialogService dialogs,
    ILocalizer localizer,
    IAppLifetime lifetime,
    RavenPaths paths,
    ShellLauncher shell,
    ILogger<StorageSettingsViewModel> logger) : ObservableObject
{
    public event Func<Task>? PreparingReset;
    public event EventHandler? RefreshRequested;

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
        // Reset ends in a restart, which ends running downloads and updates.
        if (!confirmed || !await dialogs.ConfirmStopWorkAsync())
            return;

        var resetStarted = false;
        var preferencesReset = false;
        try
        {
            // Keep admission closed until preference writes and the restart handoff finish.
            var result = await downloads.ResetAllDownloadsAsync(async () =>
            {
                resetStarted = true;
                try
                {
                    // Finish already-admitted edits before replacing their saved preferences.
                    if (PreparingReset is { } preparing)
                        foreach (var handler in preparing.GetInvocationList().Cast<Func<Task>>())
                            await handler();
                    await themeSelectorService.SetThemeAsync(AppTheme.Default);
                    await localeService.ResetToDefaultAsync();
                    await architectureSelectorService.ResetToDefaultAsync();
                    await proxyService.ResetToDefaultAsync();
                    await autoUpdate.ResetToDefaultAsync();
                    await notifications.ResetToDefaultAsync();
                    preferencesReset = true;
                }
                finally
                {
                    RefreshSections();
                }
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
            var feedback = preferencesReset ? "Settings_ResetRestartFailedContent"
                : resetStarted ? "Settings_ResetPartialFailedContent" : "Settings_ResetFailedContent";
            await dialogs.ShowMessageAsync(localizer.Get("Settings_ResetErrorTitle"), localizer.Get(feedback));
        }
    }

    private void RefreshSections()
    {
        if (RefreshRequested is not { } requested)
            return;
        foreach (var handler in requested.GetInvocationList().Cast<EventHandler>())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception error) { logger.LogError(error, "Failed to refresh settings after reset"); }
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
