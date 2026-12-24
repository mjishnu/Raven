using Windows.ApplicationModel.Core;

namespace Raven.Services;

public sealed partial class AppLifetime
{
    // A successful native restart terminates synchronously; a returned value describes failure.
    internal static void RequestRestart(Func<AppRestartFailureReason> restart)
    {
        var reason = restart();
        throw new InvalidOperationException($"Application restart failed: {reason}.");
    }
}
