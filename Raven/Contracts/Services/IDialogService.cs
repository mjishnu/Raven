using Raven.Models;

namespace Raven.Contracts.Services;

/// <summary>What closing the window does while downloads or an update pass still run.</summary>
public enum CloseChoice { KeepInBackground, CancelAndExit, Stay }

/// <summary>Shows dialogs over the main window, so view models never touch a XamlRoot.</summary>
public interface IDialogService
{
    Task ShowAppUpdatesAsync();
    Task CheckForAppUpdatesOnStartupAsync();
    Task ShowLicenseAsync();

    Task ShowMessageAsync(string title, string message);

    /// <summary>Chooses a Store build; null means the dialog was cancelled.</summary>
    Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<VersionChoice> choices, PackageVersionTarget? selected);

    /// <param name="isDestructive">Make Close the default button, so Enter doesn't confirm.</param>
    /// <returns>True when the user chose the primary button.</returns>
    Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false);

    /// <summary>
    /// Explains an install failure and offers the matching way out: elevation when admin rights are
    /// required, a force install for a version conflict, a deferred install when the app is in use,
    /// installing dependencies separately for a dependency conflict, or a plain retry.
    /// </summary>
    /// <returns>The options to retry with, or null when the user gives up.</returns>
    Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current);

    /// <summary>Explains a download failure and offers to repeat the original request.</summary>
    Task<bool> AskDownloadRetryAsync(Exception error);

    /// <summary>Explains an install failure without offering a retry (elevation is still offered).</summary>
    Task ShowInstallErrorAsync(Exception error);

    /// <summary>Asks what closing the window does while work runs.</summary>
    Task<CloseChoice> AskCloseWhileBusyAsync();

    /// <summary>
    /// Before a restart: true at once when no download or update pass runs; otherwise asks, and on yes
    /// cancels them and waits for them to end. False when the user keeps them running.
    /// </summary>
    Task<bool> ConfirmStopWorkAsync();
}
