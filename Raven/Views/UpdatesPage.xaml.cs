using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.Models;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class UpdatesPage : Page
{
    public UpdatesViewModel ViewModel { get; }

    public UpdatesPage()
    {
        ViewModel = App.GetService<UpdatesViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // Sever this transient page's x:Bind subscriptions to the singleton ViewModel,
        // which would otherwise root the page forever. Matches the MainPage/SearchPage pattern.
        Bindings.StopTracking();

        // StopTracking only unhooks the page's x:Bind listeners; the ListViews stay subscribed
        // to the singleton VM collections' CollectionChanged, which roots them (and via their
        // ItemClick handlers this whole page) for the app's lifetime. Detach them explicitly —
        // same bug class as CardViewControl.Cleanup's CardRepeater detach.
        // Must run AFTER StopTracking so the OneWay x:Bind cannot re-assert the values.
        UpdatesList.ItemsSource = null;
        CompletedUpdatesList.ItemsSource = null;
        FailedUpdatesList.ItemsSource = null;
    }

    // The item templates bind one way, so these forward clicks to the view model.

    private void ItemCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: UpdateItem item } checkBox)
            item.IsSelected = checkBox.IsChecked == true;
    }

    private void UpdateItem_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is UpdateItem item)
            ViewModel.OpenUpdateCommand.Execute(item);
    }

    private void FailedItem_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DownloadItem item)
            ViewModel.OpenFailedUpdateCommand.Execute(item);
    }

    private void CancelUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string productId })
            ViewModel.CancelUpdateCommand.Execute(productId);
    }

    private void DismissFailedItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string productId })
            ViewModel.ClearFailedUpdateCommand.Execute(productId);
    }
}
