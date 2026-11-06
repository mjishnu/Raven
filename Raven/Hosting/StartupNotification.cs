namespace Raven.Hosting;

/// <summary>Handles notification navigation on the UI thread after startup.</summary>
internal sealed class StartupNotification(Action openUpdates)
{
    private bool _ready;
    private bool _pending;

    public void Request()
    {
        if (_ready)
            openUpdates();
        else
            _pending = true;
    }

    public void CompleteStartup()
    {
        _ready = true;
        if (!_pending)
            return;
        _pending = false;
        openUpdates();
    }
}
