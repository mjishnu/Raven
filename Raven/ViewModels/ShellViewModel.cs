using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

public partial class ShellViewModel : ObservableObject
{
    [ObservableProperty]
    public partial bool IsBackEnabled { get; set; }

    [ObservableProperty]
    public partial object? Selected { get; set; }

    public INavigationService NavigationService
    {
        get;
    }

    public INavigationViewService NavigationViewService
    {
        get;
    }

    private readonly ILogger<ShellViewModel> _logger;
    private readonly ILocaleService _locale;
    private readonly StoreSearchService _store;
    private CancellationTokenSource? _suggestionCts;

    public ShellViewModel(
        INavigationService navigationService,
        INavigationViewService navigationViewService,
        ILogger<ShellViewModel> logger,
        ILocaleService locale,
        StoreSearchService store
    )
    {
        NavigationService = navigationService;
        NavigationService.Navigated += OnNavigated;
        NavigationViewService = navigationViewService;
        _logger = logger;
        _locale = locale;
        _store = store;
    }

    // Bound to AutoSuggestBox.ItemsSource. Keep the type concrete: CsWinRT only generates AOT
    // interop for collection types it can see, not for what `[...]` builds behind an interface.
    [ObservableProperty]
    public partial List<object> SearchSuggestions { get; private set; } = [];

    public void CancelSuggestions()
    {
        _suggestionCts?.Cancel();
        _suggestionCts = null;
        SearchSuggestions = [];
    }

    public async Task UpdateSuggestionsAsync(string query)
    {
        _suggestionCts?.Cancel();
        _suggestionCts = null;
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchSuggestions = [];
            return;
        }

        using var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        try
        {
            await Task.Delay(200, cts.Token);
            var result = await _store.GetSuggestionsAsync(query, _locale.Market, _locale.Language, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            SearchSuggestions = [.. result.Suggestions, .. result.Cards];
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load search suggestions");
        }
        finally
        {
            if (ReferenceEquals(_suggestionCts, cts))
                _suggestionCts = null;
        }
    }

    private void OnNavigated(object? sender, NavigationChangedEventArgs e)
    {
        IsBackEnabled = NavigationService.CanGoBack;

        if (e.PageKey == PageKeys.Settings)
        {
            Selected = NavigationViewService.SettingsItem;
            return;
        }

        var selectedItem = NavigationViewService.GetSelectedItem(e.PageKey);
        if (selectedItem != null)
        {
            Selected = selectedItem;
        }
    }
}
