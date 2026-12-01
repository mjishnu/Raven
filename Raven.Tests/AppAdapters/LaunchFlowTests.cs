using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class LaunchFlowTests
{
    private sealed class Run
    {
        public List<string> Calls { get; } = [];
        public Lease? Guard { get; set; }
        public bool Redirect { get; set; }
        public bool HeadlessRunning { get; set; }
        public bool Maintenance { get; set; }
        public IDisposable? BackgroundGuard { get; private set; }

        public (UiEntry Entry, IDisposable? Guard) Enter(LaunchArgs launch) => LaunchFlow.EnterUi(launch,
            g => { Calls.Add("background"); BackgroundGuard = g; },
            pid => Calls.Add($"wait:{pid}"),
            () => { Calls.Add("redirect"); return Redirect; },
            () => { Calls.Add("guard"); return Guard; },
            () => Calls.Add("warning"),
            () => Calls.Add("pass"),
            () => Calls.Add("handover"),
            () => HeadlessRunning,
            () => Maintenance);
    }

    [Fact]
    public void MaintenanceLaunch_ExitsBeforeRedirectionWithoutWarning()
    {
        var run = new Run { Maintenance = true };
        var (entry, guard) = run.Enter(new(null, false));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Empty(run.Calls);
    }

    [Fact]
    public void MaintenanceStartingDuringAdmission_ReleasesGuardAndExits()
    {
        var lease = new Lease();
        var maintenance = false;
        var (entry, guard) = LaunchFlow.EnterUi(new(null, false), _ => { }, _ => { }, () => false,
            () => { maintenance = true; return lease; }, () => Assert.Fail("No blocking warning during maintenance"),
            () => { }, () => { }, () => false, () => maintenance);

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.True(lease.Disposed);
    }

    [Fact]
    public void Background_LockHeld_RequestsPassAndExits()
    {
        var run = new Run();
        var (entry, guard) = run.Enter(LaunchArgs.Parse(["--wait-for-pid", "42", "--background-update"]));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Equal(["guard", "pass"], run.Calls);
    }

    [Fact]
    public void Background_HeadlessOwnerRunning_ExitsWithoutRequestingPass()
    {
        var run = new Run { HeadlessRunning = true };
        var (entry, guard) = run.Enter(LaunchArgs.Parse(["--background-update"]));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Equal(["guard"], run.Calls);
    }

    [Fact]
    public void Background_LockFree_RunsBackgroundOwnerWithGuard()
    {
        var lease = new Lease();
        var run = new Run { Guard = lease };
        var (entry, guard) = run.Enter(LaunchArgs.Parse(["--background-update"]));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Equal(["guard", "background"], run.Calls);
        Assert.Same(lease, run.BackgroundGuard);
    }

    [Fact]
    public void Background_SelfUpdateActive_ExitsWithoutTakingTheLock()
    {
        var run = new Run { Maintenance = true, Guard = new Lease() };
        var (entry, _) = run.Enter(LaunchArgs.Parse(["--background-update"]));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Empty(run.Calls);
    }

    [Fact]
    public void RedirectedLaunch_WaitsForParentAndExitsWithoutWarningOrMutex()
    {
        var run = new Run { Redirect = true };
        var (entry, guard) = run.Enter(new(42, false));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Equal(["wait:42", "redirect"], run.Calls);
        Assert.Equal(10000, LaunchFlow.ParentExitTimeoutMilliseconds);
    }

    [Fact]
    public void Ui_UiOwnerElsewhere_NoHandover_WarnsDuplicate()
    {
        var run = new Run();
        var (entry, guard) = run.Enter(new(null, false));

        Assert.Equal(UiEntry.Exit, entry);
        Assert.Null(guard);
        Assert.Equal(["redirect", "guard", "warning"], run.Calls);
        Assert.Equal("Another instance of Raven is already running.\nPlease close it before launching this one.", LaunchFlow.DuplicateWarning);
        Assert.Equal("Raven", LaunchFlow.WarningCaption);
        Assert.Equal(0x30u, LaunchFlow.WarningFlags);
    }

    [Fact]
    public void Ui_HeadlessRunning_RequestsHandoverAndAwaits()
    {
        var run = new Run { HeadlessRunning = true };
        var (entry, guard) = run.Enter(new(null, false));

        Assert.Equal(UiEntry.AwaitHandover, entry);
        Assert.Null(guard);
        Assert.Equal(["redirect", "guard", "handover"], run.Calls);
    }

    [Fact]
    public void PrimaryLaunch_HoldsItsGuardUntilTheApplicationFinishes()
    {
        var lease = new Lease();
        var run = new Run { Guard = lease, HeadlessRunning = true };
        var (entry, guard) = run.Enter(new(null, false));

        Assert.Equal(UiEntry.Owner, entry);
        Assert.Same(lease, guard);
        Assert.False(lease.Disposed);
        Assert.DoesNotContain("warning", run.Calls);
        Assert.DoesNotContain("handover", run.Calls);
        guard!.Dispose();
        Assert.True(lease.Disposed);
    }

    private sealed class Lease : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
