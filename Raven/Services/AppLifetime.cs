using Microsoft.UI.Xaml;
using Raven.Contracts.Services;

namespace Raven.Services;

public sealed partial class AppLifetime(DownloadManagerService downloads) : IAppLifetime
{
    public async Task ExitAsync()
    {
        await downloads.FlushAsync();
        Application.Current.Exit();
    }

    public async Task RestartAsync()
    {
        await downloads.FlushAsync();
        RequestRestart(() => Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty));
    }
}
