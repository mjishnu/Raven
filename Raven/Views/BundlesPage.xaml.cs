using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Views;

public sealed partial class BundlesPage : Page
{
    public BundlesViewModel ViewModel { get; }

    public BundlesPage()
    {
        ViewModel = App.GetService<BundlesViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is (ProductData product, StoreEdgeFDQuery bundle))
            ViewModel.Load(product, bundle);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // An in-flight card fetch would root this page and then navigate from it.
        ViewModel.Unload();
        Bindings.StopTracking();
        BundleRepeater.ItemsSource = null;
    }

    private void Card_Invoked(object sender, RoutedEventArgs e)
    {
        if (sender is Shared.CardTile { Card: { } card })
            _ = ViewModel.OpenProductAsync(card.ProductId, card.InstallerType);
    }
}
