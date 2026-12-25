namespace Raven.Core.Platform;

public static class NetworkErrors
{
    /// <summary>
    /// True when <paramref name="ex"/> or any of its inner exceptions is an HTTP or socket failure
    /// without a reply. A server that answered with an error status was reached, so that is not one.
    /// </summary>
    public static bool IsNetworkError(Exception ex)
    {
        if (ex is System.Net.Http.HttpRequestException { StatusCode: null } || ex is System.Net.Sockets.SocketException)
            return true;
        if (ex.InnerException != null)
            return IsNetworkError(ex.InnerException);
        return false;
    }
}
