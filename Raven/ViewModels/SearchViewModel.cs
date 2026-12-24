using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>Search results for <see cref="Query"/>, filtered by department and price.</summary>
public sealed partial class SearchViewModel : CardListViewModel
{
    // Indexed by the filter menus' order.
    private static readonly MediaTypeSearch[] MediaTypes =
        [MediaTypeSearch.All, MediaTypeSearch.Apps, MediaTypeSearch.Games, MediaTypeSearch.Fonts, MediaTypeSearch.Themes];

    private static readonly PriceType[] Prices = [PriceType.All, PriceType.Free, PriceType.Paid];

    private readonly StoreSearchService _store;

    public SearchViewModel(
        ILocaleService localeService,
        INavigationService navigationService,
        StoreSearchService store,
        ILogger<SearchViewModel> logger, ILocalizer localizer)
        : base(localeService, navigationService, logger, localizer)
    {
        _store = store;
        RefreshLocalizedFilters();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeaderText))]
    public partial string Query { get; set; } = string.Empty;

    public string HeaderText => string.IsNullOrEmpty(Query) ? string.Empty : $"\"{Query}\"";

    public override async Task ActivateAsync(object? parameter, bool isNew)
    {
        if (parameter is string query)
        {
            bool cached = HasCachedResults && Query == query;
            if (cached && !isNew)
            {
                RestoreAppliedFilters();
                return;
            }
            if (cached)
            {
                FirstVisibleIndex = 0;
                if (AppliedFilter1Index == 0 && AppliedFilter2Index == 0)
                {
                    RestoreAppliedFilters();
                    return;
                }
            }
            Query = query;
            SetFilters(0, 0);
            await LoadCardsAsync();
        }
        else if (parameter is Card card)
        {
            RestoreAppliedFilters();
            if (isNew)
                await OpenProductAsync(card.ProductId, card.InstallerType);
        }
    }

    protected override Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct) =>
        _store.SearchAsync(Query, MediaTypes[AppliedFilter1Index], Prices[AppliedFilter2Index], market, language, skip, ct);

    protected override void RefreshLocalizedFilters()
    {
        ItemSourceFilter1 =
        [
            Localizer.Get("Search_Filter_AllDepartments"),
            Localizer.Get("Filter_Apps"),
            Localizer.Get("Filter_Games"),
            Localizer.Get("Search_Filter_Fonts"),
            Localizer.Get("Search_Filter_Themes"),
        ];
        ItemSourceFilter2 =
        [
            Localizer.Get("Search_Filter_AllTypes"),
            Localizer.Get("Search_Filter_Free"),
            Localizer.Get("Search_Filter_Paid"),
        ];
    }

    protected override void ClearCache()
    {
        base.ClearCache();
        Query = string.Empty;
    }
}
