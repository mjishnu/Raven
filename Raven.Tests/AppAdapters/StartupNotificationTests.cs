using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class StartupNotificationTests
{
    [Fact]
    public void RedirectedNotificationBeforeStartup_IsDeliveredAfterNavigationIsReady()
    {
        List<string?> opened = [];
        var activation = new StartupNotification(opened.Add);

        activation.Request("P1");
        Assert.Empty(opened);

        activation.CompleteStartup();
        Assert.Equal(["P1"], opened);
    }

    [Fact]
    public void MultipleStartupNotifications_AreCoalescedButLaterClicksAreDelivered()
    {
        List<string?> opened = [];
        var activation = new StartupNotification(opened.Add);
        activation.Request("P1");
        activation.Request(null);

        activation.CompleteStartup();
        activation.CompleteStartup();
        Assert.Equal([null], opened);

        activation.Request("P2");
        activation.Request(null);
        Assert.Equal([null, "P2", null], opened);
    }
}
