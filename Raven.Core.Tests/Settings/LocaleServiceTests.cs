using StoreListings.Library;

namespace Raven.Core.Tests.Settings;

internal sealed class RecordingLanguageOverride : ILanguageOverride
{
    public List<(Lang Language, Market Market)> Applied { get; } = [];

    public void Apply(Lang language, Market market) => Applied.Add((language, market));
}

public class LocaleServiceTests
{
    private readonly MemorySettingsStore _settings = new();
    private readonly RecordingLanguageOverride _override = new();

    private LocaleService CreateService() => new(_settings, _override);

    [Fact]
    public async Task Initialize_UsesTheSavedLocale_AndAppliesIt()
    {
        _settings.Values["AppMarket"] = "GB";
        _settings.Values["AppLanguage"] = "ko";
        var service = CreateService();

        await service.InitializeAsync();

        Assert.Equal((Market.GB, Lang.ko), (service.Market, service.Language));
        Assert.Equal([(Lang.ko, Market.GB)], _override.Applied);
    }

    [Fact]
    public async Task Initialize_WithNothingSaved_DetectsTheSystemLocale_WithoutWritingSettings()
    {
        var service = CreateService();

        await service.InitializeAsync();

        Assert.Equal(LocaleService.DetectMarketFromSystem(), service.Market);
        Assert.Equal(LocaleService.DetectLanguageFromSystem(), service.Language);
        Assert.Empty(_settings.Values);
    }

    // Once the user has saved either value, an unreadable one falls back to the defaults, not to the system.
    [Fact]
    public async Task Initialize_WithOneUnknownSavedValue_KeepsTheDefaultsForIt()
    {
        _settings.Values["AppMarket"] = "Atlantis";
        var service = CreateService();

        await service.InitializeAsync();

        Assert.Equal((Market.US, Lang.en), (service.Market, service.Language));
    }

    [Fact]
    public async Task SetMarket_SavesIt_AppliesTheOverride_ThenRaisesLocaleChanged()
    {
        var service = CreateService();
        var appliedBeforeEvent = -1;
        service.LocaleChanged += (_, _) => appliedBeforeEvent = _override.Applied.Count;

        await service.SetMarketAsync(Market.FR);

        Assert.Equal("FR", _settings.Values["AppMarket"]);
        Assert.Equal([(Lang.en, Market.FR)], _override.Applied);
        Assert.Equal(1, appliedBeforeEvent);
    }

    [Fact]
    public async Task Reset_SavesTheSystemLocale()
    {
        _settings.Values["AppMarket"] = "GB";
        var service = CreateService();
        await service.InitializeAsync();

        await service.ResetToDefaultAsync();

        Assert.Equal(LocaleService.DetectMarketFromSystem().ToString(), _settings.Values["AppMarket"]);
        Assert.Equal(LocaleService.DetectLanguageFromSystem().ToString(), _settings.Values["AppLanguage"]);
    }
}
