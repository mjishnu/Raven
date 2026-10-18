using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StoreListings.Library;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class MainPage : Page
{
    public MainViewModel ViewModel { get; }

    public MainPage()
    {
        ViewModel = App.GetService<MainViewModel>();
        InitializeComponent();
        CardView.ViewModel = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        CardView.SelectedFilterIndex1 = ViewModel.Filter1Index;
        CardView.SelectedFilterIndex2 = ViewModel.Filter2Index;

        // Nothing cached to restore (first visit, Home reselected, or a load cut short by leaving):
        // load with the chosen filters.
        if (!ViewModel.HasCachedResults)
            await CardView.InitialLoadCards();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // Deterministic teardown on the reliable navigation path (Unloaded is not guaranteed).
        // Detaches the CardView's ItemsView from the singleton VM's CollectionChanged...
        CardView.Cleanup();
        // ...and severs this transient page's x:Bind subscriptions to the singleton ViewModel,
        // which otherwise keep the page (and CardView) alive forever.
        Bindings.StopTracking();
    }
}
