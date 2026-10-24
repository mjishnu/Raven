using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Helpers;
using Raven.Contracts.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

public sealed partial class StoreSettingsViewModel : ObservableObject
{
    private readonly ILocaleService _localeService;
    private readonly IAppLifetime _lifetime;
    private readonly IDialogService _dialogs;
    private readonly ILogger<StoreSettingsViewModel> _logger;
    private readonly List<(string DisplayName, Market Value)> _marketItems;
    private readonly List<(string DisplayName, Lang Value)> _languageItems;
    private bool _ready;

    public StoreSettingsViewModel(ILocaleService localeService, IAppLifetime lifetime, IDialogService dialogs, ILogger<StoreSettingsViewModel> logger)
    {
        _localeService = localeService;
        _lifetime = lifetime;
        _dialogs = dialogs;
        _logger = logger;
        _marketItems = Enum.GetValues<Market>()
            .Select(m => (GetMarketDisplayName(m), m))
            .OrderBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AllMarketNames = _marketItems.Select(x => x.DisplayName).ToList();
        SelectedMarketIndex = Math.Max(
            0,
            _marketItems.FindIndex(x => x.Value == _localeService.Market)
        );

        _languageItems = Enum.GetValues<Lang>()
            .Select(l => (GetLanguageDisplayName(l), l))
            .OrderBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AllLanguageNames = _languageItems.Select(x => x.DisplayName).ToList();
        SelectedLanguageIndex = Math.Max(
            0,
            _languageItems.FindIndex(x => x.Value == _localeService.Language)
        );

        _ready = true;
    }

    public List<string> AllMarketNames { get; }
    public List<string> AllLanguageNames { get; }
    public bool ShowRelaunchPrompt => _localeService.Language != _localeService.StartupLanguage;

    [ObservableProperty]
    public partial int SelectedMarketIndex { get; set; }
    [ObservableProperty]
    public partial int SelectedLanguageIndex { get; set; }

    partial void OnSelectedMarketIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _marketItems.Count)
            _ = _localeService.SetMarketAsync(_marketItems[value].Value).RunAndLog(_logger, "Save Store market");
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _languageItems.Count)
            _ = SetLanguageAsync(_languageItems[value].Value).RunAndLog(_logger, "Save Store language");
    }

    private async Task SetLanguageAsync(Lang language)
    {
        try { await _localeService.SetLanguageAsync(language); }
        finally { OnPropertyChanged(nameof(ShowRelaunchPrompt)); }
    }

    [RelayCommand]
    private async Task RelaunchAsync()
    {
        try
        {
            await _lifetime.RestartAsync();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to relaunch Raven");
            await _dialogs.ShowMessageAsync("Settings_RestartErrorTitle".GetLocalized(), "Settings_RestartFailedContent".GetLocalized());
        }
    }

    private static string GetMarketDisplayName(Market market)
    {
        try
        {
            return new RegionInfo(market.ToString()).EnglishName;
        }
        catch
        {
            return market.ToString();
        }
    }

    private static string GetLanguageDisplayName(Lang lang)
    {
        try
        {
            return new CultureInfo(lang.ToString()).EnglishName;
        }
        catch
        {
            return lang.ToString();
        }
    }

}
