using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml.Controls;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.ViewModels;

namespace Raven.Services;

public class NavigationViewService : INavigationViewService
{
    private readonly INavigationService _navigationService;


    private readonly MainViewModel _home;

    private NavigationView? _navigationView;

    public object? SettingsItem => _navigationView?.SettingsItem;

    public NavigationViewService(INavigationService navigationService, MainViewModel home)
    {
        _navigationService = navigationService;
        _home = home;
    }

    [MemberNotNull(nameof(_navigationView))]
    public void Initialize(NavigationView navigationView)
    {
        if (_navigationView is not null)
        {
            _navigationView.BackRequested -= OnBackRequested;
            _navigationView.ItemInvoked -= OnItemInvoked;
        }
        _navigationView = navigationView;
        _navigationView.BackRequested += OnBackRequested;
        _navigationView.ItemInvoked += OnItemInvoked;
    }

    public object? GetSelectedItem(string pageKey)
    {
        if (_navigationView != null)
        {
            return GetSelectedItem(_navigationView.MenuItems, pageKey)
                ?? GetSelectedItem(_navigationView.FooterMenuItems, pageKey);
        }

        return null;
    }

    private void OnBackRequested(
        NavigationView sender,
        NavigationViewBackRequestedEventArgs args
    ) => _navigationService.GoBack();

    private void OnItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            _navigationService.NavigateTo(PageKeys.Settings);
        }
        else
        {
            var selectedItem = args.InvokedItemContainer as NavigationViewItem;

            if (selectedItem?.GetValue(NavigationHelper.NavigateToProperty) is string pageKey)
            {
                if (pageKey == PageKeys.Home)
                {
                    // Choosing Home from the menu starts it over: default filters, fresh results.
                    _home.SetFilters(0, 0);
                    _home.HasCachedResults = false;
                }
                _navigationService.NavigateTo(pageKey);
            }
        }
    }

    private static NavigationViewItem? GetSelectedItem(IEnumerable<object> menuItems, string pageKey)
    {
        foreach (var item in menuItems.OfType<NavigationViewItem>())
        {
            if (IsMenuItemForPageType(item, pageKey))
            {
                return item;
            }

            var selectedChild = GetSelectedItem(item.MenuItems, pageKey);
            if (selectedChild != null)
            {
                return selectedChild;
            }
        }

        return null;
    }

    private static bool IsMenuItemForPageType(NavigationViewItem menuItem, string sourcePageKey)
    {
        if (menuItem.GetValue(NavigationHelper.NavigateToProperty) is string pageKey)
        {
            return pageKey == sourcePageKey;
        }

        return false;
    }
}
