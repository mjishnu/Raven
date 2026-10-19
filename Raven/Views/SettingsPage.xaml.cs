using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class SettingsPage : Page
{

    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = App.GetService<SettingsViewModel>();
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.AppUpdates.InitializeAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Bindings.StopTracking();
    }

    private void LicenseLink_Click(object sender, RoutedEventArgs e)
    {
        LicenseTextBlock.Text = LicenseText.Apache;
        LicenseLightbox.Visibility = Visibility.Visible;
    }

    private void LicenseLightboxCloseButton_Click(object sender, RoutedEventArgs e)
    {
        LicenseLightbox.Visibility = Visibility.Collapsed;
    }

    private void LicenseLightboxBackdrop_Tapped(object sender, TappedRoutedEventArgs e)
    {
        LicenseLightbox.Visibility = Visibility.Collapsed;
    }

    private void LicenseLightboxContent_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

}
