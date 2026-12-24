using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class OwnerSignalsTests
{
    private static string FakeSid() => "S-1-5-21-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void RequestPass_SignalsPassRequested()
    {
        using var signals = new OwnerSignals(FakeSid());

        signals.RequestPass();

        Assert.True(signals.PassRequested.WaitOne(1000));
        Assert.False(signals.PassRequested.WaitOne(0));
    }

    [Fact]
    public void RequestHandover_SignalsHandoverRequested()
    {
        using var signals = new OwnerSignals(FakeSid());

        signals.RequestHandover();

        Assert.True(signals.HandoverRequested.WaitOne(1000));
        Assert.False(signals.HandoverRequested.WaitOne(0));
    }

    [Fact]
    public void Signals_ReachAnotherInstanceOfTheSameAccount()
    {
        var sid = FakeSid();
        using var owner = new OwnerSignals(sid);
        using var launcher = new OwnerSignals(sid);

        launcher.RequestPass();

        Assert.True(owner.PassRequested.WaitOne(1000));
        Assert.False(owner.HandoverRequested.WaitOne(0));
    }

    [Fact]
    public void BackgroundMarker_VisibleOnlyWhileHeld()
    {
        using var signals = new OwnerSignals(FakeSid());
        Assert.False(signals.IsBackgroundOwnerRunning());

        var marker = signals.HoldBackgroundMarker();
        Assert.True(signals.IsBackgroundOwnerRunning());

        marker.Dispose();
        Assert.False(signals.IsBackgroundOwnerRunning());
    }

    [Fact]
    public void Names_AreGlobalAndPerUser()
    {
        Assert.Equal(@"Global\Raven_RunPass-S-1-5-21-1", OwnerSignals.Name("RunPass", "S-1-5-21-1"));
    }
}
