namespace Raven.Tests.Updates;

public class Fe3FlightTests
{
    // Verified against the live update service: the legacy WIF/WIS/RP ring names return Retail builds,
    // while External plus a channel branch returns that channel's builds.
    [Theory]
    [InlineData(StoreRing.Retail, "Retail", "Retail")]
    [InlineData(StoreRing.ReleasePreview, "External", "ReleasePreview")]
    [InlineData(StoreRing.Slow, "External", "Beta")]
    [InlineData(StoreRing.Fast, "External", "Dev")]
    public void GetFlight_MapsEachRingToItsDeviceAttributes(StoreRing ring, string flightRing, string branch) =>
        Assert.Equal((flightRing, branch), Fe3Defaults.GetFlight(ring));
}
