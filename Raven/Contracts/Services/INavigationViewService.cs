using Microsoft.UI.Xaml.Controls;

namespace Raven.Contracts.Services;

public interface INavigationViewService
{
    object? SettingsItem
    {
        get;
    }

    void Initialize(NavigationView navigationView);


    NavigationViewItem? GetSelectedItem(Type pageType);
}
