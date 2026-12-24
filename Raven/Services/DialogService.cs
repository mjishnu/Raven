using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Models;
using Raven.ViewModels;
using Raven.Views.Dialogs;

namespace Raven.Services;

public sealed class DialogService(AppUpdateService appUpdates, UpdateDialogViewModel updateDialog, ShellLauncher shell, IWindowProvider window, DialogCoordinator dialogs, AppShutdownService shutdown, BackgroundWork work, ILocalizer localizer) : IDialogService
{
    public async Task CheckForAppUpdatesOnStartupAsync()
    {
        if (await appUpdates.GetStartupReleaseAsync() is { } release)
            await ShowUpdateDialogAsync(release);
    }

    public Task ShowAppUpdatesAsync() => ShowUpdateDialogAsync(null);

    private Task ShowUpdateDialogAsync(GitHubReleaseInfo? release) => dialogs.RunAsync(async () =>
    {
        var dialog = new UpdateDialogContent(updateDialog, release) { XamlRoot = window.Window.Content.XamlRoot };
        try { await dialog.ShowAsync(); }
        finally { await updateDialog.EndAsync(); }
        return true;
    });

    private Task<ContentDialogResult> ShowAsync(ContentDialog dialog) =>
        dialogs.RunAsync(async () => await dialog.ShowAsync());

    public async Task ShowLicenseAsync()
    {
        var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "License.txt"));
        var dialog = CreateDialog("Settings_LicenseDialogTitle/Text".GetLocalized(), new LicenseContent(text),
            "Settings_LicenseDialogClose/Content".GetLocalized());
        // As wide as the old license view; the default dialog is narrower.
        dialog.Resources["ContentDialogMaxWidth"] = 720d;
        await ShowAsync(dialog);
    }

    private static string InstallTitle => "Install_Dialog_Title".GetLocalized();

    public async Task ShowMessageAsync(string title, string message) =>
        await ShowAsync(CreateDialog(title, Text(message), "Common_OK".GetLocalized()));

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string primaryButtonText,
        string closeButtonText,
        bool isDestructive = false
    )
    {
        var dialog = CreateDialog(title, Text(message), closeButtonText);
        dialog.PrimaryButtonText = primaryButtonText;
        dialog.DefaultButton = isDestructive ? ContentDialogButton.Close : ContentDialogButton.Primary;
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public Task<PackageVersionTarget?> SelectVersionAsync(
        string appTitle,
        IReadOnlyList<VersionChoice> choices,
        PackageVersionTarget? selected) => dialogs.RunAsync<PackageVersionTarget?>(async () =>
    {
        if (choices.Count == 0)
            return null;

        var content = new VersionSelectionContent(choices, selected, localizer);
        var dialog = CreateDialog(
            localizer.Format("AppPage_Version_DialogTitle", appTitle),
            content,
            localizer.Get("AppPage_Version_Cancel"));
        dialog.PrimaryButtonText = localizer.Get("AppPage_Version_Select");
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (window.Window.Content is FrameworkElement root)
            dialog.RequestedTheme = root.ActualTheme;
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? content.SelectedVersion : null;
    });

    public Task<bool> AskDownloadRetryAsync(Exception error) => ConfirmAsync(
        localizer.Get("AppPage_Error_DownloadFailedTitle"),
        InstallErrorMessages.GetFriendlyErrorMessage(error, localizer),
        localizer.Get("AppPage_Btn_Retry"), localizer.Get("Common_Cancel"));

    public async Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current)
    {
        if (await TryOfferElevationAsync(error))
            return null;

        if (!current.ForceUpdateFromAnyVersion && DeploymentErrors.IsForceInstallable(error))
        {
            var force = await ConfirmAsync(
                InstallTitle,
                InstallErrorMessages.GetFriendlyErrorMessage(error, localizer),
                "Install_Btn_ForceInstall".GetLocalized(),
                "Common_OK".GetLocalized()
            );
            return force ? current with { ForceUpdateFromAnyVersion = true, Policy = InstallPolicy.ForceShutdown } : null;
        }

        return await AskRetryAsync(error, current);
    }

    public async Task ShowInstallErrorAsync(Exception error)
    {
        if (!await TryOfferElevationAsync(error))
            await ShowMessageAsync(InstallTitle, InstallErrorMessages.GetFriendlyErrorMessage(error, localizer));
    }

    public async Task<CloseChoice> AskCloseWhileBusyAsync()
    {
        var dialog = CreateDialog(localizer.Get("BackgroundWork_CloseTitle"),
            Text(localizer.Get("BackgroundWork_CloseContent")), localizer.Get("BackgroundWork_BackToRaven"));
        dialog.PrimaryButtonText = localizer.Get("BackgroundWork_KeepRunning");
        dialog.SecondaryButtonText = localizer.Get("BackgroundWork_CancelAndExit");
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => CloseChoice.KeepInBackground,
            ContentDialogResult.Secondary => CloseChoice.CancelAndExit,
            _ => CloseChoice.Stay,
        };
    }

    public async Task<bool> ConfirmStopWorkAsync()
    {
        if (!work.IsBusy)
            return true;
        if (!await ConfirmAsync(localizer.Get("BackgroundWork_StopTitle"), localizer.Get("BackgroundWork_StopContent"),
                localizer.Get("BackgroundWork_Continue"), localizer.Get("BackgroundWork_Back"), isDestructive: true))
            return false;
        await work.CancelAllAsync();
        return true;
    }

    /// <summary>The retry dialog: deferred install when the app is in use, separate dependencies, or plain retry.</summary>
    private async Task<PackageInstallOptions?> AskRetryAsync(Exception error, PackageInstallOptions current)
    {
        var blockingProcesses = DeploymentErrors.ParseBlockingProcesses(error);
        var isAppInUse = blockingProcesses.Count > 0
            || DeploymentErrors.IsPackagesInUse(error);
        var isDependencyConflict = !isAppInUse && DeploymentErrors.IsDependencyProvidedButNotUsedError(error);

        var content = new StackPanel { Spacing = 8 };
        var dialog = CreateDialog(InstallTitle, content, "Common_Cancel".GetLocalized());
        dialog.DefaultButton = ContentDialogButton.Primary;

        if (isAppInUse)
        {
            content.Children.Add(Text("Install_Error_AppInUse".GetLocalized()));
            if (blockingProcesses.Count > 0)
            {
                content.Children.Add(Text("Install_Error_AppInUse_Processes".GetLocalized(), new Thickness(0, 8, 0, 0)));
                var list = new StackPanel { Spacing = 4, Margin = new Thickness(12, 4, 0, 0) };
                foreach (var process in blockingProcesses)
                    list.Children.Add(Text($"• {process}", isSemiBold: true));
                content.Children.Add(list);
            }
            content.Children.Add(Text("Install_Error_DeferredInstallDescription".GetLocalized(), new Thickness(0, 8, 0, 0), isSecondary: true));
            dialog.PrimaryButtonText = "Install_Btn_DeferredInstall".GetLocalized();
        }
        else if (isDependencyConflict)
        {
            content.Children.Add(Text("Install_Error_DependencyProvidedButNotUsed".GetLocalized()));
            content.Children.Add(Text(InstallErrorMessages.GetFriendlyErrorMessage(error, localizer), new Thickness(0, 8, 0, 0), isSecondary: true));
            dialog.PrimaryButtonText = "Install_Btn_InstallDependenciesSeparately".GetLocalized();
            dialog.SecondaryButtonText = "Install_Btn_Retry".GetLocalized();
        }
        else
        {
            content.Children.Add(Text(InstallErrorMessages.GetFriendlyErrorMessage(error, localizer)));
            dialog.PrimaryButtonText = "Install_Btn_Retry".GetLocalized();
        }

        var retry = current with { Policy = InstallPolicy.ForceShutdown };
        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary when isAppInUse => current with { Policy = InstallPolicy.DeferIfInUse },
            ContentDialogResult.Primary when isDependencyConflict => retry with { InstallDependenciesSeparately = true },
            ContentDialogResult.Primary => retry,
            ContentDialogResult.Secondary => retry,
            _ => null,
        };
    }

    /// <summary>
    /// When the error needs admin rights and Raven isn't elevated, offers to relaunch as
    /// administrator (and exits if the user accepts). Returns false for any other error.
    /// </summary>
    private async Task<bool> TryOfferElevationAsync(Exception error)
    {
        if (!DeploymentErrors.IsAdminRequired(error) || DeploymentErrors.IsRunningAsAdministrator())
            return false;

        var relaunch = await ConfirmAsync(
            InstallTitle,
            InstallErrorMessages.GetFriendlyErrorMessage(error, localizer),
            "Install_Btn_RunAsAdmin".GetLocalized(),
            "Common_OK".GetLocalized()
        );

        // The elevated instance takes over.
        if (relaunch)
        {
            if (!await ConfirmStopWorkAsync())
                return true;

            await shutdown.RunAsync(() =>
            {
                if (!shell.TryRelaunchAsAdministrator(Environment.GetCommandLineArgs().Skip(1).ToArray()))
                    return false;
                Application.Current.Exit();
                return true;
            });
        }

        return true;
    }

    // Dialogs built in code don't pick up the implicit Fluent style (rounded corners) on their own.
    private ContentDialog CreateDialog(string title, object content, string closeButtonText) =>
        new()
        {
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title,
            Content = content,
            CloseButtonText = closeButtonText,
            XamlRoot = window.Window.Content.XamlRoot,
        };

    private static TextBlock Text(string text, Thickness? margin = null, bool isSecondary = false, bool isSemiBold = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        if (margin is { } m)
            block.Margin = m;
        if (isSecondary)
            block.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        if (isSemiBold)
            block.FontWeight = FontWeights.SemiBold;
        return block;
    }
}
