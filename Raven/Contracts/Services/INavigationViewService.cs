
namespace Raven.Contracts.Services;

public interface INavigationViewService
{
    object? SettingsItem
    {
        get;
    }



    object? GetSelectedItem(string pageKey);
}
