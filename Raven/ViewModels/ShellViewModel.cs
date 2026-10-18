using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Navigation;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Views;
using StoreListings.Library;
using Windows.System;

namespace Raven.ViewModels;

public partial class ShellViewModel : ObservableRecipient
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

    private readonly IDialogService _dialogs;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly ILocaleService _locale;
    private readonly StoreSearchService _store;
    private readonly SideloadingCheckService _sideloading;
    private readonly ShellLauncher _shell;
    private CancellationTokenSource? _suggestionCts;

    public ShellViewModel(
        INavigationService navigationService,
        INavigationViewService navigationViewService,
        IDialogService dialogs,
        ILogger<ShellViewModel> logger,
        ILocaleService locale,
        StoreSearchService store,
        SideloadingCheckService sideloading,
        ShellLauncher shell
    )
    {
        NavigationService = navigationService;
        NavigationService.Navigated += OnNavigated;
        NavigationViewService = navigationViewService;
        _dialogs = dialogs;
        _logger = logger;
        _locale = locale;
        _store = store;
        _sideloading = sideloading;
        _shell = shell;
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

    /// <summary>Raven installs packages, which needs sideloading; offers to open the setting if it's off.</summary>
    public async Task CheckSideloadingAsync()
    {
        if (_sideloading.IsSideloadingEnabled())
            return;

        _logger.LogWarning("Sideloading is disabled on this device");

        if (await _dialogs.ConfirmAsync(
                "Sideloading_DisabledTitle".GetLocalized(),
                "Sideloading_DisabledMessage".GetLocalized(),
                "Sideloading_EnableButton".GetLocalized(),
                "Sideloading_CancelButton".GetLocalized()))
        {
            await _shell.OpenDeveloperSettingsAsync();
        }
    }

    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        IsBackEnabled = NavigationService.CanGoBack;

        if (e.SourcePageType == typeof(SettingsPage))
        {
            Selected = NavigationViewService.SettingsItem;
            return;
        }

        var selectedItem = NavigationViewService.GetSelectedItem(e.SourcePageType);
        if (selectedItem != null)
        {
            Selected = selectedItem;
        }
    }
}
