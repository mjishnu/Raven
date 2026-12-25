using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

public enum SearchType
{
    Url,
    ProductId,
    PackageFamilyName,
}

/// <summary>Opens an app directly from a Store URL, a product ID or a package family name.</summary>
public partial class AdvancedSearchViewModel : StorePageViewModel
{
    private readonly INavigationService _navigationService;
    private readonly ILocaleService _localeService;
    private readonly StoreSearchService _store;
    private CancellationTokenSource? _searchCts;

    public AdvancedSearchViewModel(INavigationService navigationService, ILocaleService localeService, StoreSearchService store,
        ILogger<AdvancedSearchViewModel> logger, ILocalizer localizer)
        : base(navigationService, logger, localizer)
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
    public partial bool HasErrorMessage { get; private set; }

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
        SearchType.ProductId => Localizer.Get("AdvancedSearch_Placeholder_ProductId"),
        SearchType.PackageFamilyName => Localizer.Get("AdvancedSearch_Placeholder_Pfn"),
        _ => Localizer.Get("AdvancedSearch_Placeholder_Url"),
    };

    partial void OnSelectedTypeIndexChanged(int value) => ShowHelp();

    /// <summary>Back to the help cards; cancels a search still running (the page is being left).</summary>
    public void Reset()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        IsLoading = false;
        Error = null;
        ShowHelp();
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = Query.Trim();
        if (query.Length == 0)
        {
            ShowError(Localizer.Get("AdvancedSearch_Error_EmptyQuery"));
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        RetryAction = SearchAsync;
        IsLoading = true;
        Error = null;
        HasErrorMessage = false;
        ShowInfoCards = false;
        try
        {
            if (await ResolveProductIdAsync(query, token) is not { } productId)
                return;

            await _navigationService.OpenProductAsync(productId, InstallerType.Unknown, token);
            Query = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (NetworkErrors.IsNetworkError(ex))
        {
            await ShowErrorAsync(ex, token, ex.Message);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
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
                if (Uri.TryCreate(query, UriKind.Absolute, out var url)
                    && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
                    && (url.Host.Equals("apps.microsoft.com", StringComparison.OrdinalIgnoreCase)
                        || url.Host.Equals("www.microsoft.com", StringComparison.OrdinalIgnoreCase)
                        || url.Host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase)))
                {
                    var productId = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                    if (productId is not null)
                        return Uri.UnescapeDataString(productId);
                }
                ShowError(Localizer.Get("AdvancedSearch_Error_InvalidUrl"));
                return null;

            case SearchType.PackageFamilyName:
                try
                {
                    var productId = await _store.FindProductIdByPackageFamilyNameAsync(
                        query, _localeService.Market, _localeService.Language, token);
                    token.ThrowIfCancellationRequested();
                    if (productId is not null)
                        return productId;
                    ShowError(Localizer.Get("AdvancedSearch_Error_NoPfnResult"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !NetworkErrors.IsNetworkError(ex))
                {
                    if (!token.IsCancellationRequested)
                        ShowError(Localizer.Format("AdvancedSearch_Error_FailedLookup", ex.Message));
                }
                return null;

            default:
                return query;
        }
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        HasErrorMessage = true;
        ShowInfoCards = false;
    }

    private void ShowHelp()
    {
        HasErrorMessage = false;
        ErrorMessage = string.Empty;
        ShowInfoCards = true;
    }
}
