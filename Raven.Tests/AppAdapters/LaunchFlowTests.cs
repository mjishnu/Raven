using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class LaunchFlowTests
{
    [Fact]
    public void MaintenanceLaunch_ExitsBeforeRedirectionWithoutWarning()
    {
        var calls = new List<string>();
        using var guard = LaunchFlow.EnterUi(new(null, false), () => calls.Add("background"),
            _ => calls.Add("wait"), () => { calls.Add("redirect"); return false; },
            () => { calls.Add("guard"); return new Lease(); }, () => calls.Add("warning"), () => true);

        Assert.Null(guard);
        Assert.Empty(calls);
    }

    [Fact]
    public void MaintenanceStartingDuringAdmission_ReleasesGuardAndExits()
    {
        var lease = new Lease();
        var maintenance = false;
        using var guard = LaunchFlow.EnterUi(new(null, false), () => { }, _ => { }, () => false,
            () => { maintenance = true; return lease; }, () => Assert.Fail("No blocking warning during maintenance"),
            () => maintenance);

        Assert.Null(guard);
        Assert.True(lease.Disposed);
    }

    [Fact]
    public void BackgroundUpdate_BypassesPidWaitRedirectionAndUiGuard()
    {
        var calls = new List<string>();
        using var guard = LaunchFlow.EnterUi(LaunchArgs.Parse(["--wait-for-pid", "42", "--background-update"]),
            () => calls.Add("background"), _ => calls.Add("wait"),
            () => { calls.Add("redirect"); return false; },
            () => { calls.Add("guard"); return null; }, () => calls.Add("warning"));

        Assert.Null(guard);
        Assert.Equal(["background"], calls);
    }

    [Fact]
    public void RedirectedLaunch_WaitsForParentAndExitsWithoutWarningOrMutex()
    {
        var calls = new List<string>();
        using var guard = LaunchFlow.EnterUi(new(42, false), () => calls.Add("background"),
            pid => calls.Add($"wait:{pid}"), () => { calls.Add("redirect"); return true; },
            () => { calls.Add("guard"); return null; }, () => calls.Add("warning"));

        Assert.Null(guard);
        Assert.Equal(["wait:42", "redirect"], calls);
        Assert.Equal(10000, LaunchFlow.ParentExitTimeoutMilliseconds);
    }

    [Fact]
    public void SeparateCopy_WhenMutexIsOwned_ShowsOriginalWarningAndExits()
    {
        var calls = new List<string>();
        using var guard = LaunchFlow.EnterUi(new(null, false), () => calls.Add("background"),
            _ => calls.Add("wait"), () => { calls.Add("redirect"); return false; },
            () => { calls.Add("guard"); return null; }, () => calls.Add("warning"));

        Assert.Null(guard);
        Assert.Equal(["redirect", "guard", "warning"], calls);
        Assert.Equal("Another instance of Raven is already running.\nPlease close it before launching this one.", LaunchFlow.DuplicateWarning);
        Assert.Equal("Raven", LaunchFlow.WarningCaption);
        Assert.Equal(0x30u, LaunchFlow.WarningFlags);
    }

    [Fact]
    public void PrimaryLaunch_HoldsItsGuardUntilTheApplicationFinishes()
    {
        var lease = new Lease();
        var warned = false;
        using (var guard = LaunchFlow.EnterUi(new(null, false), () => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), () => false, () => lease, () => warned = true))
        {
            Assert.Same(lease, guard);
            Assert.False(lease.Disposed);
            Assert.False(warned);
        }
        Assert.True(lease.Disposed);
    }

    private sealed class Lease : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
