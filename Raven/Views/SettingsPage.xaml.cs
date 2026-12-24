using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    public static bool CanEdit(bool loading, bool resetting) => !loading && !resetting;

    public SettingsPage()
    {
        ViewModel = App.GetService<SettingsViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Bindings.Update();
        AutoUpdateAppsRepeater.ItemsSource = ViewModel.AutoUpdate.FilteredApps;
        AutoUpdateHistoryRepeater.ItemsSource = ViewModel.AutoUpdate.History;
        ViewModel.LoadCommand.Execute(null);
    }

    private void AutoUpdateAppsSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) =>
        ViewModel.AutoUpdate.AppSearchQuery = sender.Text;

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Bindings.StopTracking();
        AutoUpdateAppsRepeater.ItemsSource = null;
        AutoUpdateHistoryRepeater.ItemsSource = null;
    }
}
