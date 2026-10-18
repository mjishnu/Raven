using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.Services;

public sealed class DialogService(AppUpdatePromptService appUpdates, ShellLauncher shell) : IDialogService
{
    private const int ERROR_PACKAGES_IN_USE = unchecked((int)0x80073D02);

    public Task ShowAppUpdatesAsync() =>
        appUpdates.ShowManualUpdateDialogAsync(((FrameworkElement)App.MainWindow.Content).XamlRoot);

    private static string InstallTitle => "Install_Dialog_Title".GetLocalized();

    public async Task ShowMessageAsync(string title, string message) =>
        await CreateDialog(title, Text(message), "Common_OK".GetLocalized()).ShowAsync();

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
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current)
    {
        if (await TryOfferElevationAsync(error))
            return null;

        if (!current.ForceUpdateFromAnyVersion && DeploymentErrors.IsForceInstallable(error))
        {
            var force = await ConfirmAsync(
                InstallTitle,
                InstallErrorMessages.GetFriendlyErrorMessage(error),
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
            await ShowMessageAsync(InstallTitle, InstallErrorMessages.GetFriendlyErrorMessage(error));
    }

    /// <summary>The retry dialog: deferred install when the app is in use, separate dependencies, or plain retry.</summary>
    private async Task<PackageInstallOptions?> AskRetryAsync(Exception error, PackageInstallOptions current)
    {
        var blockingProcesses = DeploymentErrors.ParseBlockingProcesses(error);
        var isAppInUse = blockingProcesses.Count > 0
            || DeploymentErrors.TryGetDeploymentCOMException(error)?.HResult == ERROR_PACKAGES_IN_USE;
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
            content.Children.Add(Text(InstallErrorMessages.GetFriendlyErrorMessage(error), new Thickness(0, 8, 0, 0), isSecondary: true));
            dialog.PrimaryButtonText = "Install_Btn_InstallDependenciesSeparately".GetLocalized();
            dialog.SecondaryButtonText = "Install_Btn_Retry".GetLocalized();
        }
        else
        {
            content.Children.Add(Text(InstallErrorMessages.GetFriendlyErrorMessage(error)));
            dialog.PrimaryButtonText = "Install_Btn_Retry".GetLocalized();
        }

        var retry = current with { Policy = InstallPolicy.ForceShutdown };
        return await dialog.ShowAsync() switch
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
            InstallErrorMessages.GetFriendlyErrorMessage(error),
            "Install_Btn_RunAsAdmin".GetLocalized(),
            "Common_OK".GetLocalized()
        );

        // The elevated instance takes over.
        if (relaunch && shell.TryRelaunchAsAdministrator(Environment.GetCommandLineArgs().Skip(1).ToArray()))
            Environment.Exit(0);

        return true;
    }

    private static ContentDialog CreateDialog(string title, object content, string closeButtonText) =>
        new()
        {
            Title = title,
            Content = content,
            CloseButtonText = closeButtonText,
            XamlRoot = App.MainWindow.Content.XamlRoot,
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
