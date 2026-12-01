using Raven.Helpers;

namespace Raven.Tests.AppAdapters;

public sealed class MouseNavigationDebounceTests
{
    private const ulong Ms = 1000; // pointer timestamps are in microseconds

    [Fact]
    public void FirstPress_IsAccepted()
    {
        Assert.True(new MouseNavigationDebounce().Accept(5_000 * Ms));
    }

    [Fact]
    public void ChatteringSwitch_CountsAsOnePress()
    {
        // One physical press, as a worn back button reported it: three presses 55 ms and 71 ms apart.
        var debounce = new MouseNavigationDebounce();

        Assert.True(debounce.Accept(1_000 * Ms));
        Assert.False(debounce.Accept(1_055 * Ms));
        Assert.False(debounce.Accept(1_126 * Ms));
    }

    [Fact]
    public void DeliberateSecondPress_IsAccepted()
    {
        var debounce = new MouseNavigationDebounce();

        Assert.True(debounce.Accept(1_000 * Ms));
        Assert.True(debounce.Accept(1_250 * Ms));
    }

    [Fact]
    public void PressAfterAChatterTrain_IsMeasuredFromItsLastBounce()
    {
        var debounce = new MouseNavigationDebounce();

        Assert.True(debounce.Accept(1_000 * Ms));
        Assert.False(debounce.Accept(1_100 * Ms));
        Assert.False(debounce.Accept(1_200 * Ms));
        Assert.True(debounce.Accept(1_400 * Ms));
    }

    [Fact]
    public void EarlierTimestamp_IsAccepted()
    {
        var debounce = new MouseNavigationDebounce();

        Assert.True(debounce.Accept(1_000 * Ms));
        Assert.True(debounce.Accept(10 * Ms));
    }
}
