using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.Platform;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>
/// A paged list of Store cards shown by <c>CardViewControl</c> (Home and Search). The view models
/// are singletons, so the loaded cards and scroll position survive navigating away and back.
/// </summary>
public abstract partial class CardListViewModel : ObservableObject
{
    private readonly ILocaleService _localeService;
    protected ILocalizer Localizer { get; }

    private readonly INavigationService _navigation;
    private readonly ILogger _logger;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _navigationCts;

    protected CardListViewModel(ILocaleService localeService, INavigationService navigation, ILogger logger, ILocalizer localizer)
    {
        _localeService = localeService;
        Localizer = localizer;
        _navigation = navigation;
        _logger = logger;
        Cards.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmptyVisible));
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

    protected int AppliedFilter1Index { get; private set; }
    protected int AppliedFilter2Index { get; private set; }

    public int Filter1Index
    {
        get => field;
        set
        {
            SetProperty(ref field, Math.Max(0, value));
        }
    }

    public int Filter2Index
    {
        get => field;
        set
        {
            SetProperty(ref field, Math.Max(0, value));
        }
    }

    [ObservableProperty]
    public partial List<string> ItemSourceFilter1 { get; protected set; } = [];

    [ObservableProperty]
    public partial List<string> ItemSourceFilter2 { get; protected set; } = [];

    /// <summary>Selects the filters for the next load.</summary>
    public void SetFilters(int filter1Index, int filter2Index)
    {
        Filter1Index = filter1Index;
        Filter2Index = filter2Index;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsContentVisible), nameof(IsEmptyVisible))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsContentVisible), nameof(IsEmptyVisible))]
    public partial bool IsLoadingMore { get; private set; }

    public bool IsBusy => IsLoading || IsLoadingMore;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError), nameof(IsContentVisible), nameof(IsEmptyVisible))]
    public partial string ErrorTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorSubtitle { get; private set; } = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorGlyph))]
    public partial bool IsOffline { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorTitle);

    public bool IsContentVisible => !IsLoading && !HasError;
    public bool IsEmptyVisible => !IsBusy && !HasError && Cards.Count == 0;
    public string ErrorGlyph => IsOffline ? "\uF384" : "\uEBA0";

    protected void RestoreAppliedFilters() => SetFilters(AppliedFilter1Index, AppliedFilter2Index);

    public virtual Task ActivateAsync(object? parameter, bool isNew)
    {
        if (!HasCachedResults)
            return LoadCardsAsync();
        RestoreAppliedFilters();
        return Task.CompletedTask;
    }

    public async Task LoadCardsAsync()
    {
        CancelPendingWork();
        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        HasCachedResults = false;
        AppliedFilter1Index = Filter1Index;
        AppliedFilter2Index = Filter2Index;
        OnFiltersChanged();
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
            await AppendCardsAsync(_currentSkipItem, cts.Token);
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
        _currentSkipItem = skip + cards.Count;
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
        ErrorSubtitle = IsOffline ? Localizer.Get("Network_Offline/Subtitle") : string.Empty;
        ErrorTitle = IsOffline ? Localizer.Get("Network_Offline/Title") : Localizer.Format(key, error.Message);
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
        AppliedFilter1Index = 0;
        AppliedFilter2Index = 0;
        OnFiltersChanged();
    }
}
