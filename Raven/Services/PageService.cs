using Raven.ViewModels;
using Raven.Views;

namespace Raven.Services;

public sealed class PageService
{
    private readonly Dictionary<string, Type> _pages = new()
    {
        [typeof(MainViewModel).FullName!] = typeof(MainPage),
        [typeof(AppViewModel).FullName!] = typeof(AppPage),
        [typeof(BundlesViewModel).FullName!] = typeof(BundlesPage),
        [typeof(SearchViewModel).FullName!] = typeof(SearchPage),
        [typeof(SettingsViewModel).FullName!] = typeof(SettingsPage),
        [typeof(DownloadsViewModel).FullName!] = typeof(DownloadsPage),
        [typeof(InstallationsViewModel).FullName!] = typeof(InstallationsPage),
        [typeof(UpdatesViewModel).FullName!] = typeof(UpdatesPage),
        [typeof(Advanced_SearchViewModel).FullName!] = typeof(Advanced_SearchPage),
    };

    public Type GetPageType(string key) => _pages.TryGetValue(key, out var page)
        ? page
        : throw new ArgumentException($"Page not found: {key}", nameof(key));
}
