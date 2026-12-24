using Raven.Contracts.Services;
using Raven.Views;

namespace Raven.Services;

public sealed class PageService
{
    private readonly Dictionary<string, Type> _pages = new()
    {
        [PageKeys.Home] = typeof(MainPage),
        [PageKeys.App] = typeof(AppPage),
        [PageKeys.Bundles] = typeof(BundlesPage),
        [PageKeys.Search] = typeof(SearchPage),
        [PageKeys.Settings] = typeof(SettingsPage),
        [PageKeys.Downloads] = typeof(DownloadsPage),
        [PageKeys.Installations] = typeof(InstallationsPage),
        [PageKeys.Updates] = typeof(UpdatesPage),
        [PageKeys.AdvancedSearch] = typeof(AdvancedSearchPage),
    };

    public string GetPageKey(Type pageType) => _pages.First(pair => pair.Value == pageType).Key;

    public Type GetPageType(string key) => _pages.TryGetValue(key, out var page)
        ? page
        : throw new ArgumentException($"Page not found: {key}", nameof(key));
}
