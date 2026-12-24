using Raven.Contracts.Services;

namespace Raven.Services;

public sealed class WindowProvider(Func<WinUIEx.WindowEx> getWindow) : IWindowProvider
{
    public WinUIEx.WindowEx Window => getWindow();
}
