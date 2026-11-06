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
    private int _marketRevision;
    private int _languageRevision;
    private bool _marketSaveFailed;
    private bool _languageSaveFailed;

    internal Task PendingSave { get; private set; } = Task.CompletedTask;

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage))]
    public partial bool HasError { get; private set; }

    public string ErrorMessage => HasError ? "Settings_PreferenceSaveFailed".GetLocalized() : string.Empty;

    public void Refresh()
    {
        ++_marketRevision;
        ++_languageRevision;
        _marketSaveFailed = _languageSaveFailed = false;
        HasError = false;
        _ready = false;
        try
        {
            SelectedMarketIndex = Math.Max(0, _marketItems.FindIndex(item => item.Value == _localeService.Market));
            SelectedLanguageIndex = Math.Max(0, _languageItems.FindIndex(item => item.Value == _localeService.Language));
            OnPropertyChanged(nameof(ShowRelaunchPrompt));
        }
        finally
        {
            _ready = true;
        }
    }

    partial void OnSelectedMarketIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _marketItems.Count)
        {
            _marketSaveFailed = false;
            UpdateSaveError();
            PendingSave = Task.WhenAll(PendingSave, SetMarketAsync(_marketItems[value].Value, ++_marketRevision));
        }
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _languageItems.Count)
        {
            _languageSaveFailed = false;
            UpdateSaveError();
            PendingSave = Task.WhenAll(PendingSave, SetLanguageAsync(_languageItems[value].Value, ++_languageRevision));
        }
    }

    private async Task SetMarketAsync(Market market, int revision)
    {
        try { await _localeService.SetMarketAsync(market); }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save Store market");
            if (revision != _marketRevision)
                return;
            _ready = false;
            try { SelectedMarketIndex = Math.Max(0, _marketItems.FindIndex(item => item.Value == _localeService.Market)); }
            finally { _ready = true; }
            _marketSaveFailed = true;
            UpdateSaveError();
        }
    }

    private async Task SetLanguageAsync(Lang language, int revision)
    {
        try { await _localeService.SetLanguageAsync(language); }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save Store language");
            if (revision != _languageRevision)
                return;
            _ready = false;
            try { SelectedLanguageIndex = Math.Max(0, _languageItems.FindIndex(item => item.Value == _localeService.Language)); }
            finally { _ready = true; }
            _languageSaveFailed = true;
            UpdateSaveError();
        }
        finally { OnPropertyChanged(nameof(ShowRelaunchPrompt)); }
    }

    private void UpdateSaveError() => HasError = _marketSaveFailed || _languageSaveFailed;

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
