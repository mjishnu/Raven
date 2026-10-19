using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;

namespace Raven.Services;

public sealed class UiDispatcher(DispatcherQueue dispatcher) : IUiDispatcher
{
    public void RunOnUIThread(Action action)
    {
        if (dispatcher.HasThreadAccess)
            action();
        else
            _ = dispatcher.TryEnqueue(() => action());
    }
}
