using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

public enum SearchType
{
    Url,
    ProductId,
    PackageFamilyName,
}

/// <summary>Opens an app directly from a Store URL, a product ID or a package family name.</summary>
public partial class Advanced_SearchViewModel : ObservableRecipient
{
    private readonly INavigationService _navigationService;
    private readonly ILocaleService _localeService;
    private readonly StoreSearchService _store;
    private CancellationTokenSource? _searchCts;

    [GeneratedRegex(@".+/([^/?]+)(?:\?|$)")]
    private static partial Regex ProductIdFromUrlRegex();

    public Advanced_SearchViewModel(INavigationService navigationService, ILocaleService localeService, StoreSearchService store)
    {
        _store = store;
        _navigationService = navigationService;
        _localeService = localeService;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlaceholderText))]
    public partial int SelectedTypeIndex { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowInfoCards { get; private set; } = true;

    private SearchType SelectedSearchType => SelectedTypeIndex switch
    {
        1 => SearchType.ProductId,
        2 => SearchType.PackageFamilyName,
        _ => SearchType.Url,
    };

    public string PlaceholderText => SelectedSearchType switch
    {
        SearchType.ProductId => "AdvancedSearch_Placeholder_ProductId".GetLocalized(),
        SearchType.PackageFamilyName => "AdvancedSearch_Placeholder_Pfn".GetLocalized(),
        _ => "AdvancedSearch_Placeholder_Url".GetLocalized(),
    };

    partial void OnSelectedTypeIndexChanged(int value) => ShowHelp();

    /// <summary>Back to the help cards; cancels a search still running (the page is being left).</summary>
    public void Reset()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        IsLoading = false;
        ShowHelp();
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = Query.Trim();
        if (query.Length == 0)
        {
            ShowError("AdvancedSearch_Error_EmptyQuery".GetLocalized());
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        IsLoading = true;
        HasError = false;
        ShowInfoCards = false;
        try
        {
            if (await ResolveProductIdAsync(query, token) is not { } productId)
                return;

            await _navigationService.OpenProductAsync(productId, InstallerType.Unknown, token);
            Query = string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            // A cancelled search belongs to a page that is gone; Reset() runs on the next visit.
            if (!token.IsCancellationRequested)
                IsLoading = false;
        }
    }

    /// <summary>The product ID the query names, or null (with the error shown) if it names none.</summary>
    private async Task<string?> ResolveProductIdAsync(string query, CancellationToken token)
    {
        switch (SelectedSearchType)
        {
            case SearchType.Url:
                var match = ProductIdFromUrlRegex().Match(query);
                if (match.Success)
                    return match.Groups[1].Value;
                ShowError("AdvancedSearch_Error_InvalidUrl".GetLocalized());
                return null;

            case SearchType.PackageFamilyName:
                try
                {
                    var productId = await _store.FindProductIdByPackageFamilyNameAsync(
                        query, _localeService.Market, _localeService.Language, token);
                    if (productId is not null)
                        return productId;
                    ShowError("AdvancedSearch_Error_NoPfnResult".GetLocalized());
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ShowError("AdvancedSearch_Error_FailedLookup".GetLocalizedFormat(ex.Message));
                }
                return null;

            default:
                return query;
        }
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        HasError = true;
        ShowInfoCards = false;
    }

    private void ShowHelp()
    {
        HasError = false;
        ErrorMessage = string.Empty;
        ShowInfoCards = true;
    }
}
