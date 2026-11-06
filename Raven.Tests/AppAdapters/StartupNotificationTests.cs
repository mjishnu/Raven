using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class StartupNotificationTests
{
    [Fact]
    public void RedirectedNotificationBeforeStartup_IsDeliveredAfterNavigationIsReady()
    {
        var opened = 0;
        var activation = new StartupNotification(() => opened++);

        activation.Request();
        Assert.Equal(0, opened);

        activation.CompleteStartup();
        Assert.Equal(1, opened);
    }

    [Fact]
    public void MultipleStartupNotifications_AreCoalescedButLaterClicksAreDelivered()
    {
        var opened = 0;
        var activation = new StartupNotification(() => opened++);
        activation.Request();
        activation.Request();

        activation.CompleteStartup();
        activation.CompleteStartup();
        Assert.Equal(1, opened);

        activation.Request();
        activation.Request();
        Assert.Equal(3, opened);
    }
}
