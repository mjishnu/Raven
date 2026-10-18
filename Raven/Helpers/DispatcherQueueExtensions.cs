using Microsoft.UI.Dispatching;

namespace Raven.Helpers;

public static class DispatcherQueueExtensions
{
    public static void RunOnUIThread(this DispatcherQueue dispatcher, Action action)
    {
        if (dispatcher.HasThreadAccess)
            action();
        else
            dispatcher.TryEnqueue(() => action());
    }
}
