using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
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
        Bindings.StopTracking();
        UpdatesList.ItemsSource = null;
        GroupedUpdates.Source = null;
    }

    public static bool Not(bool value) => !value;
    public static string FormatVersions(bool visible, string installed, string store) =>
        visible ? $"{installed} {"UpdatesPage_VersionSeparator/Text".GetLocalized()} {store}" : string.Empty;

    private void ItemCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: UpdateItem item } checkBox)
            item.IsSelected = checkBox.IsChecked == true;
    }

    private void UpdateRow_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is UpdateRow { Failure: { } failure })
            ViewModel.OpenFailedUpdateCommand.Execute(failure);
        else if (e.ClickedItem is UpdateRow { Item: { } item })
            ViewModel.OpenUpdateCommand.Execute(item);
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

public sealed partial class UpdateRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? UpdateTemplate { get; set; }
    public DataTemplate? FailureTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        item is UpdateRow { Failure: not null } ? FailureTemplate : UpdateTemplate;
}
