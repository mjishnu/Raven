using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>Home: the Store's recommendation lists (top free, top paid, …) for apps or games.</summary>
public sealed partial class MainViewModel : CardListViewModel
{
    // Indexed by the filter menus' order.
    private static readonly MediaTypeRecommendation[] MediaTypes = [MediaTypeRecommendation.Apps, MediaTypeRecommendation.Games];

    private static readonly Category[] Categories =
        [Category.TopFree, Category.TopPaid, Category.TopTrending, Category.Deal, Category.TopGrossing];

    public MainViewModel(ILocaleService localeService, INavigationService navigationService, ILogger<MainViewModel> logger)
        : base(localeService, navigationService, logger)
    {
        RefreshLocalizedFilters();
    }

    /// <summary>The selected category's name.</summary>
    [ObservableProperty]
    public partial string HeaderText { get; private set; } = string.Empty;

    protected override Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct) => GetCardsAsync(
        StoreEdgeFDQuery.GetRecommendations(
            Categories[Filter2Index],
            DeviceFamily.Desktop,
            market,
            language,
            MediaTypes[Filter1Index],
            skip,
            cancellationToken: ct
        ));

    protected override void OnFiltersChanged() => UpdateHeader();

    protected override void RefreshLocalizedFilters()
    {
        ItemSourceFilter1 = ["Filter_Apps".GetLocalized(), "Filter_Games".GetLocalized()];
        ItemSourceFilter2 =
        [
            "Filter_TopFree".GetLocalized(),
            "Filter_TopPaid".GetLocalized(),
            "Filter_TopTrending".GetLocalized(),
            "Filter_Specials".GetLocalized(),
            "Filter_BestSelling".GetLocalized(),
        ];
        UpdateHeader();
    }

    private void UpdateHeader()
    {
        if (Filter2Index < ItemSourceFilter2.Count)
            HeaderText = ItemSourceFilter2[Filter2Index];
    }
}
