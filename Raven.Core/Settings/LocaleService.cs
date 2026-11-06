using StoreListings.Library;

namespace Raven.Core.Settings;

/// <summary>
/// The Store market and language Raven queries with. Saved choices win; with none saved, both come
/// from the Windows region and display language. Initializing never writes settings; only the
/// user's choices (and Reset) do. Every change is passed to <see cref="ILanguageOverride"/>.
/// Awaits stay on the caller's context: <see cref="LocaleChanged"/> subscribers update UI state.
/// </summary>
public sealed class LocaleService(ISettingsStore settings, ILanguageOverride languageOverride) : ILocaleService
{
    public Market Market { get; private set; } = Market.US;

    public Lang Language { get; private set; } = Lang.en;

    private Lang? _startupLanguage;
    public Lang StartupLanguage => _startupLanguage ?? Language;

    public event EventHandler? LocaleChanged;

    public async Task InitializeAsync()
    {
        var savedMarket = await settings.GetAsync(RavenSettings.Market);
        var savedLang = await settings.GetAsync(RavenSettings.Language);

        var hasExistingSettings = savedMarket != null || savedLang != null;

        if (savedMarket != null && Enum.TryParse<Market>(savedMarket, out var market) && Enum.IsDefined(market))
            Market = market;
        else if (!hasExistingSettings)
            Market = DetectMarketFromSystem();

        if (savedLang != null && Enum.TryParse<Lang>(savedLang, out var lang) && Enum.IsDefined(lang))
            Language = lang;
        else if (!hasExistingSettings)
            Language = DetectLanguageFromSystem();

        _startupLanguage ??= Language;
        languageOverride.Apply(Language, Market);
    }

    public async Task SetMarketAsync(Market market)
    {
        await settings.SetAsync(RavenSettings.Market, market.ToString());
        Market = market;
        Changed();
    }

    public async Task SetLanguageAsync(Lang language)
    {
        await settings.SetAsync(RavenSettings.Language, language.ToString());
        Language = language;
        Changed();
    }

    public async Task ResetToDefaultAsync()
    {
        var market = DetectMarketFromSystem();
        var language = DetectLanguageFromSystem();
        await settings.SetAsync(RavenSettings.Market, market.ToString());
        Market = market;
        try
        {
            await settings.SetAsync(RavenSettings.Language, language.ToString());
            Language = language;
        }
        finally
        {
            // A partial reset still publishes only the values that reached persistence.
            Changed();
        }
    }

    private void Changed()
    {
        languageOverride.Apply(Language, Market);
        LocaleChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The Windows home region as a Store market, else <see cref="Market.US"/>.</summary>
    public static Market DetectMarketFromSystem()
    {
        try
        {
            var region = Windows.System.UserProfile.GlobalizationPreferences.HomeGeographicRegion;
            if (!string.IsNullOrEmpty(region) && Enum.TryParse<Market>(region, true, out var market))
                return market;
        }
        catch { }
        return Market.US;
    }

    /// <summary>The first Windows display language as a Store language, else <see cref="Lang.en"/>.</summary>
    public static Lang DetectLanguageFromSystem()
    {
        try
        {
            var languages = Windows.System.UserProfile.GlobalizationPreferences.Languages;
            if (languages?.Count > 0)
            {
                var tag = languages[0];
                var code = tag.Contains('-') ? tag.Split('-')[0].ToLowerInvariant() : tag.ToLowerInvariant();
                if (Enum.TryParse<Lang>(code, true, out var lang))
                    return lang;
            }
        }
        catch { }
        return Lang.en;
    }
}
