using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>Search results for <see cref="Query"/>, filtered by department and price.</summary>
public sealed partial class SearchViewModel : CardListViewModel
{
    // Indexed by the filter menus' order.
    private static readonly MediaTypeSearch[] MediaTypes =
        [MediaTypeSearch.All, MediaTypeSearch.Apps, MediaTypeSearch.Games, MediaTypeSearch.Fonts, MediaTypeSearch.Themes];

    private static readonly PriceType[] Prices = [PriceType.All, PriceType.Free, PriceType.Paid];

    public SearchViewModel(ILocaleService localeService, INavigationService navigationService, ILogger<SearchViewModel> logger)
        : base(localeService, navigationService, logger)
    {
        RefreshLocalizedFilters();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeaderText))]
    public partial string Query { get; set; } = string.Empty;

    public string HeaderText => string.IsNullOrEmpty(Query) ? string.Empty : $"\"{Query}\"";

    protected override Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct) => GetCardsAsync(
        StoreEdgeFDQuery.GetSearchProduct(
            Query,
            DeviceFamily.Desktop,
            market,
            language,
            skip,
            MediaTypes[Filter1Index],
            Prices[Filter2Index],
            ct
        ));

    protected override void RefreshLocalizedFilters()
    {
        ItemSourceFilter1 =
        [
            "Search_Filter_AllDepartments".GetLocalized(),
            "Filter_Apps".GetLocalized(),
            "Filter_Games".GetLocalized(),
            "Search_Filter_Fonts".GetLocalized(),
            "Search_Filter_Themes".GetLocalized(),
        ];
        ItemSourceFilter2 =
        [
            "Search_Filter_AllTypes".GetLocalized(),
            "Search_Filter_Free".GetLocalized(),
            "Search_Filter_Paid".GetLocalized(),
        ];
    }

    protected override void ClearCache()
    {
        base.ClearCache();
        Query = string.Empty;
    }
}
