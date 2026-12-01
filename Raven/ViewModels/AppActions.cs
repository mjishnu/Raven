using Raven.Contracts.Services;

namespace Raven.ViewModels;

/// <summary>What AppPage's install button can do.</summary>
public enum AppAction
{
    Install,
    Update,
    Open,
    Retry,
    Download,
    PendingRestart,
}

/// <param name="LastAttemptFailed">The last install or download for the app failed or was cancelled.</param>
/// <param name="WasDownloadOnly">That last attempt was a download without install.</param>
/// <param name="HasUpdate">The app is installed and the Store has a newer version.</param>
/// <param name="SelectedVersionInstalled">The version picked on the page is the one installed.</param>
public readonly record struct AppActionState(bool LastAttemptFailed, bool WasDownloadOnly, bool IsInstalled, bool HasUpdate, bool IsPendingRestart = false, bool HasSelectedVersion = false, bool SelectedVersionInstalled = false);

/// <summary>The install button's rules: its natural action and the alternatives in its menu.</summary>
public static class AppActions
{
    public static AppAction Natural(AppActionState state) =>
        state.IsPendingRestart ? AppAction.PendingRestart
        : state.HasSelectedVersion ? (state.SelectedVersionInstalled ? AppAction.Open : AppAction.Install)
        : state.LastAttemptFailed ? AppAction.Retry
        : state.HasUpdate ? AppAction.Update
        : state.IsInstalled ? AppAction.Open
        : AppAction.Install;

    /// <param name="natural">The action <see cref="Natural"/> picked.</param>
    /// <param name="chosen">The alternative the user picked from the menu, if any.</param>
    public static List<AppAction> Menu(AppAction natural, AppAction? chosen, AppActionState state)
    {
        // "Retry" is not a mode the user picks; in the menu it stands for what it would retry.
        var naturalMode = natural == AppAction.Retry ? RetryAs(state) : natural;

        switch (chosen ?? natural)
        {
            case AppAction.PendingRestart:
                return [AppAction.Open, AppAction.Download];

            case AppAction.Download:
                var menu = Alternatives(naturalMode).Where(a => a != AppAction.Download).Prepend(naturalMode).ToList();
                if (natural == AppAction.Retry && state.IsInstalled && !menu.Contains(AppAction.Open))
                    menu.Add(AppAction.Open);
                return menu;

            case AppAction.Open when chosen is not null:
                return [naturalMode, .. Alternatives(naturalMode).Where(a => a != AppAction.Open)];

            case AppAction.Retry:
                // Retry repeats the last attempt, so offer the other mode.
                AppAction otherMode = state.WasDownloadOnly ? RetryAs(state) : AppAction.Download;
                return state.IsInstalled ? [otherMode, AppAction.Open] : [otherMode];

            case AppAction.Install when state.IsInstalled:
                // A reinstall over an installed app: keep Open one click away.
                return [AppAction.Open, .. Alternatives(AppAction.Install)];

            case var current:
                return [.. Alternatives(current)];
        }
    }

    public static string ToDisplayText(this AppAction action, ILocalizer localizer) =>
        action switch
        {
            AppAction.PendingRestart => localizer.Get("Status_PendingRestart"),
            AppAction.Install => localizer.Get("AppPage_Btn_Install"),
            AppAction.Update => localizer.Get("AppPage_Btn_Update"),
            AppAction.Open => localizer.Get("AppPage_Btn_Open"),
            AppAction.Retry => localizer.Get("AppPage_Btn_Retry"),
            _ => localizer.Get("AppPage_Btn_Download"),
        };

    private static AppAction RetryAs(AppActionState state) => state.HasUpdate ? AppAction.Update : AppAction.Install;

    private static AppAction[] Alternatives(AppAction action) =>
        action switch
        {
            AppAction.PendingRestart => [AppAction.Open, AppAction.Download],
            AppAction.Open => [AppAction.Install, AppAction.Download],
            AppAction.Update => [AppAction.Open, AppAction.Download],
            AppAction.Install or AppAction.Retry => [AppAction.Download],
            _ => [],
        };
}
