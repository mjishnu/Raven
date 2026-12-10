using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Raven.Services;

/// <summary>
/// Windows App SDK app notifications. They fail when Raven is elevated, or self-contained without the
/// Singleton package; failures are logged and ignored.
/// </summary>
public sealed class AppNotifications(ILogger<AppNotifications> logger)
{
    private const string ProductIdArgument = "productId";

    /// <summary>The app a clicked notification names; null when it names none.</summary>
    public static string? ProductId(AppNotificationActivatedEventArgs args) =>
        args.Arguments.TryGetValue(ProductIdArgument, out var productId) && !string.IsNullOrEmpty(productId) ? productId : null;

    /// <summary>
    /// Starts delivering clicks on Raven's notifications to <paramref name="invoked"/>, with the app the
    /// notification names; it runs on a thread-pool thread.
    /// </summary>
    public void RegisterForUi(Action<string?> invoked)
    {
        try
        {
            if (!AppNotificationManager.IsSupported())
            {
                logger.LogInformation("App notifications aren't supported here; clicks on them won't be handled");
                return;
            }

            var manager = AppNotificationManager.Default;
            // The handler goes first: Register() can deliver the click that launched this process.
            manager.NotificationInvoked += (_, args) =>
            {
                try
                {
                    invoked(ProductId(args));
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "Couldn't handle a click on an app notification");
                }
            };
            manager.Register();
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Couldn't register for app notifications");
        }
    }

    public void Unregister()
    {
        try
        {
            AppNotificationManager.Default.Unregister();
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Couldn't unregister from app notifications");
        }
    }

    /// <summary>Shows the notification from the UI process, which is already registered.</summary>
    public void Show(AutoUpdateNotification notification) => TryShow(manager => manager.Show(Build(notification)));

    /// <summary>
    /// Shows the notification from the windowless process, then unregisters so that a click starts
    /// a new (UI) Raven instead of waiting on this process.
    /// </summary>
    public void ShowFromBackground(AutoUpdateNotification notification) => TryShow(manager =>
    {
        manager.Register();
        try
        {
            manager.Show(Build(notification));
        }
        finally
        {
            Unregister();
        }
    });

    private void TryShow(Action<AppNotificationManager> show)
    {
        try
        {
            if (!AppNotificationManager.IsSupported())
            {
                logger.LogInformation("App notifications aren't supported here; not showing the update result");
                return;
            }

            show(AppNotificationManager.Default);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Couldn't show the update notification");
        }
    }

    private static AppNotification Build(AutoUpdateNotification notification)
    {
        var builder = new AppNotificationBuilder().AddText(notification.Title);
        foreach (var line in notification.Lines)
            builder.AddText(line);
        if (notification.ProductId is { } productId)
            builder.AddArgument(ProductIdArgument, productId);
        return builder.BuildNotification();
    }
}
