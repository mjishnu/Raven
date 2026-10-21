using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.Platform;

namespace Raven.Services;

public sealed class StartupTasks(IDialogService dialogs, SideloadingCheckService sideloading,
    ShellLauncher shell, ILogger<StartupTasks> logger, ILocalizer localizer, SelfUpdateMaintenance updateMaintenance)
{
    private Task? _initialization;
    public Task InitializeAsync() => _initialization ??= RunAsync();

    private async Task RunAsync()
    {
        try
        {
            await updateMaintenance.CleanupAsync();
        }
        catch (Exception error) { logger.LogWarning(error, "Self-update startup cleanup failed"); }
        try
        {
            if (updateMaintenance.HasFailure)
            {
                await dialogs.ShowMessageAsync(localizer.Get("Settings_UpdaterErrorTitle"), localizer.Get("Settings_UpdaterPreviousFailure"));
                updateMaintenance.AcknowledgeFailure();
            }
        }
        catch (Exception error) { logger.LogWarning(error, "Self-update startup maintenance failed"); }
        await CheckSideloadingAsync();
        await dialogs.CheckForAppUpdatesOnStartupAsync();
    }

    /// <summary>Raven installs packages, which needs sideloading; offers to open the setting if it's off.</summary>
    public async Task CheckSideloadingAsync()
    {
        if (sideloading.IsSideloadingEnabled())
            return;

        logger.LogWarning("Sideloading is disabled on this device");

        if (await dialogs.ConfirmAsync(
                localizer.Get("Sideloading_DisabledTitle"),
                localizer.Get("Sideloading_DisabledMessage"),
                localizer.Get("Sideloading_EnableButton"),
                localizer.Get("Sideloading_CancelButton")))
        {
            await shell.OpenDeveloperSettingsAsync();
        }
    }

}
