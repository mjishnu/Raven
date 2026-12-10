namespace Raven.Hosting;

/// <summary>Handles notification navigation on the UI thread after startup.</summary>
/// <param name="open">Opens the app with the given Store ID, or Updates when it is null.</param>
internal sealed class StartupNotification(Action<string?> open)
{
    private bool _ready;
    private bool _pending;
    private string? _pendingProductId;

    public void Request(string? productId)
    {
        if (_ready)
        {
            open(productId);
            return;
        }

        _pending = true;
        _pendingProductId = productId;
    }

    public void CompleteStartup()
    {
        _ready = true;
        if (!_pending)
            return;
        _pending = false;
        open(_pendingProductId);
        _pendingProductId = null;
    }
}
