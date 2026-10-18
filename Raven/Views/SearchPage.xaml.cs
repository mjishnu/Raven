using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StoreListings.Library;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class SearchPage : Page
{
    public SearchViewModel ViewModel { get; }

    public SearchPage()
    {
        ViewModel = App.GetService<SearchViewModel>();
        InitializeComponent();
        CardView.ViewModel = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string query)
        {
            if (ViewModel.HasCachedResults && ViewModel.Query == query)
            {
                if (e.NavigationMode == NavigationMode.New)
                {
                    ViewModel.FirstVisibleIndex = 0;
                    // if filter changed
                    if (ViewModel.Filter1Index != 0 || ViewModel.Filter2Index != 0)
                    {
                        CardView.SelectedFilterIndex1 = 0;
                        CardView.SelectedFilterIndex2 = 0;
                        await CardView.ApplyFilters();
                        return;
                    }
                }
                CardView.SelectedFilterIndex1 = ViewModel.Filter1Index;
                CardView.SelectedFilterIndex2 = ViewModel.Filter2Index;
            }
            else
            {
                // A new query, or one whose results were dropped: search it unfiltered, as the boxes show.
                ViewModel.Query = query;
                CardView.SelectedFilterIndex1 = 0;
                CardView.SelectedFilterIndex2 = 0;
                await CardView.ApplyFilters();
            }
        }
        else if (e.Parameter is Card card)
        {
            // On Back the cached results show again; show the filters they were loaded with.
            CardView.SelectedFilterIndex1 = ViewModel.Filter1Index;
            CardView.SelectedFilterIndex2 = ViewModel.Filter2Index;

            // Forward navigations only: this entry stays in the back stack, and re-running
            // the product navigation on NavigationMode.Back would trap the user (Back from
            // AppPage would immediately re-open AppPage, re-fetching the product each time).
            // On Back, fall through and show the cached search results instead.
            if (e.NavigationMode == NavigationMode.New)
            {
                _ = ViewModel.OpenProductAsync(card.ProductId, card.InstallerType);
            }
        }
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
