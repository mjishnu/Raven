using Raven.ViewModels;
using static Raven.ViewModels.AppAction;

namespace Raven.Tests.AppAdapters;

public sealed class AppActionsTests
{
    private static readonly AppActionState NotInstalled = new(LastAttemptFailed: false, WasDownloadOnly: false, IsInstalled: false, HasUpdate: false);
    private static readonly AppActionState Installed = NotInstalled with { IsInstalled = true };
    private static readonly AppActionState Outdated = Installed with { HasUpdate = true };

    [Fact]
    public void StagedUpdate_OffersPendingRestartBeforeRetryOrUpdate()
    {
        var state = Outdated with { LastAttemptFailed = true, IsPendingRestart = true };
        Assert.Equal(PendingRestart, AppActions.Natural(state));
        Assert.Equal([Open, Download], AppActions.Menu(PendingRestart, null, state));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SelectedVersion_OffersInstallOverOpenUpdateAndRetry(bool update, bool failed)
    {
        var state = Installed with { HasUpdate = update, LastAttemptFailed = failed, HasSelectedVersion = true };
        Assert.Equal(Install, AppActions.Natural(state));
        Assert.Equal([Open, Download], AppActions.Menu(Install, null, state));
        Assert.Equal(PendingRestart, AppActions.Natural(state with { IsPendingRestart = true }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SelectedVersionThatIsInstalled_OffersOpenWithReinstallInTheMenu(bool update, bool failed)
    {
        var state = Installed with { HasUpdate = update, LastAttemptFailed = failed, HasSelectedVersion = true, SelectedVersionInstalled = true };
        Assert.Equal(Open, AppActions.Natural(state));
        Assert.Equal([Install, Download], AppActions.Menu(Open, null, state));
    }

    [Fact]
    public void Natural_PrefersRetry_ThenUpdateOrOpen_ThenInstall()
    {
        Assert.Equal(Retry, AppActions.Natural(Outdated with { LastAttemptFailed = true }));
        Assert.Equal(Update, AppActions.Natural(Outdated));
        Assert.Equal(Open, AppActions.Natural(Installed));
        Assert.Equal(Install, AppActions.Natural(NotInstalled));
    }

    [Fact]
    public void Menu_ForTheNaturalAction_OffersItsAlternatives()
    {
        Assert.Equal([Install, Download], AppActions.Menu(Open, chosen: null, Installed));
        Assert.Equal([Open, Download], AppActions.Menu(Update, chosen: null, Outdated));
        Assert.Equal([Download], AppActions.Menu(Install, chosen: null, NotInstalled));
    }

    [Fact]
    public void Menu_DownloadChosen_ShowsTheRealActionFirst_AndOpenWhenAFailedAppIsStillInstalled()
    {
        Assert.Equal([Update, Open], AppActions.Menu(Update, Download, Outdated));
        Assert.Equal([Install], AppActions.Menu(Install, Download, NotInstalled));
        Assert.Equal([Install, Open], AppActions.Menu(Retry, Download, Installed with { LastAttemptFailed = true }));
        Assert.Equal([Update, Open], AppActions.Menu(Retry, Download, Outdated with { LastAttemptFailed = true }));
    }

    [Fact]
    public void Menu_OpenChosenOverUpdate_ShowsUpdateAndDownload()
    {
        Assert.Equal([Update, Download], AppActions.Menu(Update, Open, Outdated));
    }

    [Fact]
    public void Menu_Retry_OffersTheOtherMode_AndOpenWhenInstalled()
    {
        var failed = NotInstalled with { LastAttemptFailed = true };

        Assert.Equal([Download], AppActions.Menu(Retry, chosen: null, failed));
        Assert.Equal([Download, Open], AppActions.Menu(Retry, chosen: null, failed with { IsInstalled = true }));
        Assert.Equal([Install], AppActions.Menu(Retry, chosen: null, failed with { WasDownloadOnly = true }));
        Assert.Equal([Update, Open], AppActions.Menu(Retry, chosen: null, Outdated with { LastAttemptFailed = true, WasDownloadOnly = true }));
    }

    [Fact]
    public void Menu_InstallChosen_OffersOpenFirstWhenInstalled()
    {
        Assert.Equal([Open, Download], AppActions.Menu(Open, Install, Installed));
        Assert.Equal([Open, Download], AppActions.Menu(Retry, Install, Installed with { LastAttemptFailed = true }));
        Assert.Equal([Download], AppActions.Menu(Retry, Install, NotInstalled with { LastAttemptFailed = true }));
    }
}
