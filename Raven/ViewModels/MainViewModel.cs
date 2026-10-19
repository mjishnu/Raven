using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>Home: the Store's recommendation lists (top free, top paid, …) for apps or games.</summary>
public sealed partial class MainViewModel : CardListViewModel
{
    // Indexed by the filter menus' order.
    private static readonly MediaTypeRecommendation[] MediaTypes = [MediaTypeRecommendation.Apps, MediaTypeRecommendation.Games];

    private static readonly Category[] Categories =
        [Category.TopFree, Category.TopPaid, Category.TopTrending, Category.Deal, Category.TopGrossing];

    private readonly StoreSearchService _store;

    public MainViewModel(
        ILocaleService localeService,
        INavigationService navigationService,
        StoreSearchService store,
        ILogger<MainViewModel> logger, ILocalizer localizer)
        : base(localeService, navigationService, logger, localizer)
    {
        _store = store;
        RefreshLocalizedFilters();
    }

    /// <summary>The selected category's name.</summary>
    [ObservableProperty]
    public partial string HeaderText { get; private set; } = string.Empty;

    protected override Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct) =>
        _store.GetRecommendationsAsync(Categories[AppliedFilter2Index], MediaTypes[AppliedFilter1Index], market, language, skip, ct);

    protected override void OnFiltersChanged() => UpdateHeader();

    protected override void RefreshLocalizedFilters()
    {
        ItemSourceFilter1 = [Localizer.Get("Filter_Apps"), Localizer.Get("Filter_Games")];
        ItemSourceFilter2 =
        [
            Localizer.Get("Filter_TopFree"),
            Localizer.Get("Filter_TopPaid"),
            Localizer.Get("Filter_TopTrending"),
            Localizer.Get("Filter_Specials"),
            Localizer.Get("Filter_BestSelling"),
        ];
        UpdateHeader();
    }

    private void UpdateHeader()
    {
        if (AppliedFilter2Index < ItemSourceFilter2.Count)
            HeaderText = ItemSourceFilter2[AppliedFilter2Index];
    }
}
