using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.Models;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class DownloadsPage : Page
{
    public DownloadsViewModel ViewModel { get; }

    public DownloadsPage()
    {
        ViewModel = App.GetService<DownloadsViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // Sever this transient page's x:Bind subscriptions to the singleton ViewModel
        // (the ListView's ItemsSource is the singleton DownloadManagerService collection),
        // which would otherwise root the page forever. Matches the MainPage/SearchPage pattern.
        Bindings.StopTracking();

        // StopTracking only unhooks the page's x:Bind listeners; the ListView itself stays
        // subscribed to the singleton collection's CollectionChanged, which roots the ListView
        // (and via its ItemClick handler this whole page) for the app's lifetime. Detach it
        // explicitly — same bug class as CardViewControl.Cleanup's CardRepeater detach.
        // Must run AFTER StopTracking so the OneWay x:Bind cannot re-assert the value.
        DownloadsList.ItemsSource = null;
    }

    // The item template binds one way, so these forward clicks to the view model.

    private void DownloadsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DownloadItem item)
            ViewModel.OpenAppCommand.Execute(item);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string productId })
            ViewModel.CancelCommand.Execute(productId);
    }

    private void DeleteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string productId })
            ViewModel.RemoveCommand.Execute(productId);
    }
}
