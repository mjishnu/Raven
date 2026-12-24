using Microsoft.UI.Xaml;
using Raven.Contracts.Services;

namespace Raven.Services;

public sealed partial class AppLifetime(AppShutdownService shutdown) : IAppLifetime
{
    public Task ExitAsync() => shutdown.RunAsync(() => Application.Current.Exit());

    public Task RestartAsync() => shutdown.RunAsync(() =>
        RequestRestart(() => Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty)));
}
