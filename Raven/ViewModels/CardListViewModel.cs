using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using StoreListings.Library;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.Platform;
using Raven.Helpers;

namespace Raven.ViewModels;

/// <summary>
/// A paged list of Store cards shown by <c>CardViewControl</c> (Home and Search). The view models
/// are singletons, so the loaded cards and scroll position survive navigating away and back.
/// </summary>
public abstract partial class CardListViewModel : ObservableRecipient
{
    private readonly ILocaleService _localeService;

    private readonly INavigationService _navigation;
    private readonly ILogger _logger;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _navigationCts;

    protected CardListViewModel(ILocaleService localeService, INavigationService navigation, ILogger logger)
    {
        _localeService = localeService;
        _navigation = navigation;
        _logger = logger;
        // Cached cards are in the old language/market.
        localeService.LocaleChanged += (_, _) =>
        {
            RefreshLocalizedFilters();
            ClearCache();
        };
    }

    public ObservableCollection<Card> Cards { get; } = [];

    private int _currentSkipItem;

    public int FirstVisibleIndex { get; set; }

    public bool HasMoreItems { get; private set; }

    public bool HasCachedResults { get; set; }

    public int Filter1Index { get; private set; }

    public int Filter2Index { get; private set; }

    [ObservableProperty]
    public partial List<string> ItemSourceFilter1 { get; protected set; } = [];

    [ObservableProperty]
    public partial List<string> ItemSourceFilter2 { get; protected set; } = [];

    /// <summary>Selects the filters for the next load.</summary>
    public void SetFilters(int filter1Index, int filter2Index)
    {
        Filter1Index = filter1Index;
        Filter2Index = filter2Index;
        OnFiltersChanged();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial bool IsLoadingMore { get; private set; }

    public bool IsBusy => IsLoading || IsLoadingMore;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorSubtitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsOffline { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorTitle);

    public async Task LoadCardsAsync()
    {
        CancelPendingWork();
        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        HasCachedResults = false;
        HasMoreItems = false;
        Cards.Clear();
        _currentSkipItem = 0;
        FirstVisibleIndex = 0;
        IsLoading = true;
        try
        {
            await AppendCardsAsync(0, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                SetError(ex, "CardView_Error_LoadFailed");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                IsLoading = false;
            }
        }
    }

    public async Task LoadMoreCardsAsync()
    {
        if (IsBusy || !HasMoreItems)
            return;
        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        IsLoadingMore = true;
        try
        {
            await AppendCardsAsync(_currentSkipItem + 25, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Retry the same page after a transient failure, rather than skipping its cards.
            if (!cts.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to load more cards");
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                IsLoadingMore = false;
            }
        }
    }

    private async Task AppendCardsAsync(int skip, CancellationToken ct)
    {
        var cards = await QueryAsync(_localeService.Market, _localeService.Language, skip, ct);
        ct.ThrowIfCancellationRequested();
        _currentSkipItem = skip;
        HasMoreItems = cards.Count > 0;
        foreach (var card in cards)
            Cards.Add(card);
        HasCachedResults = true;
    }

    public async Task OpenProductAsync(string productId, InstallerType installerType)
    {
        _navigationCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _navigationCts = cts;
        ErrorTitle = string.Empty;
        IsLoading = true;
        try
        {
            await _navigation.OpenProductAsync(productId, installerType, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                SetError(ex, "CardView_Error_OpenFailed");
        }
        finally
        {
            if (ReferenceEquals(_navigationCts, cts))
            {
                _navigationCts = null;
                IsLoading = false;
            }
        }
    }

    private void SetError(Exception error, string key)
    {
        IsOffline = NetworkErrors.IsNetworkError(error);
        ErrorSubtitle = IsOffline ? "Network_Offline/Subtitle".GetLocalized() : string.Empty;
        ErrorTitle = IsOffline ? "Network_Offline/Title".GetLocalized() : key.GetLocalizedFormat(error.Message);
        if (!IsOffline)
            _logger.LogError(error, "Failed to load Store content");
    }

    public void CancelPendingWork()
    {
        _loadCts?.Cancel();
        _navigationCts?.Cancel();
        _loadCts = null;
        _navigationCts = null;
        ErrorTitle = string.Empty;
        IsLoading = false;
        IsLoadingMore = false;
    }

    protected abstract Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct);

    protected static async Task<IReadOnlyList<Card>> GetCardsAsync(Task<Result<StoreEdgeFDQuery>> request)
    {
        var result = await request;
        return result.IsSuccess ? result.Value.Cards : throw result.Exception;
    }

    protected virtual void OnFiltersChanged() { }

    protected abstract void RefreshLocalizedFilters();

    protected virtual void ClearCache()
    {
        CancelPendingWork();
        Cards.Clear();
        HasCachedResults = false;
        _currentSkipItem = 0;
        FirstVisibleIndex = 0;
        SetFilters(0, 0);
    }
}
