using Microsoft.UI.Xaml;
using Raven.Contracts.Services;

namespace Raven.Services;

public sealed class AppLifetime(DownloadManagerService downloads) : IAppLifetime
{
    public async Task ExitAsync()
    {
        await downloads.FlushAsync();
        Application.Current.Exit();
    }

    public async Task RestartAsync()
    {
        await downloads.FlushAsync();
        Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty);
    }
}
