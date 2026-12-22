using Microsoft.Extensions.Logging.Abstractions;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class PreferenceSaveFailureTests
{
    [Fact]
    public async Task FailedArchitectureSave_RestoresTheActiveSelection()
    {
        var store = new ControlledStore { FailKey = RavenSettings.PreferredArchitecture.Key };
        var architecture = new ArchitectureSelectorService(store);
        await architecture.InitializeAsync();
        var model = new ArchitectureSettingsViewModel(architecture, NullLogger<ArchitectureSettingsViewModel>.Instance);
        var original = model.SelectedArchitectureIndex;

        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("X86");
        await model.PendingSave;

        Assert.Equal(original, model.SelectedArchitectureIndex);
        Assert.Equal("x64", architecture.SelectedArchRid);
        Assert.True(model.HasError);
        Assert.Equal("Settings_PreferenceSaveFailed", model.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStorePreferenceSave_RestoresOnlyTheFailedSelection(bool language)
    {
        var store = new ControlledStore { FailKey = language ? RavenSettings.Language.Key : RavenSettings.Market.Key };
        var locale = new LocaleService(store, new NoLanguageOverride());
        await locale.InitializeAsync();
        var model = new StoreSettingsViewModel(locale, null!, null!, NullLogger<StoreSettingsViewModel>.Instance);
        var original = language ? model.SelectedLanguageIndex : model.SelectedMarketIndex;

        if (language) model.SelectedLanguageIndex = LanguageIndex(model, Lang.ko);
        else model.SelectedMarketIndex = MarketIndex(model, Market.GB);
        await model.PendingSave;

        Assert.Equal(original, language ? model.SelectedLanguageIndex : model.SelectedMarketIndex);
        Assert.Equal((Market.US, Lang.en), (locale.Market, locale.Language));
        Assert.False(model.ShowRelaunchPrompt);
        Assert.True(model.HasError);
        Assert.Equal("Settings_PreferenceSaveFailed", model.ErrorMessage);
    }

    [Fact]
    public async Task FailedRingSave_RestoresTheSavedRing()
    {
        var store = new ControlledStore { FailKey = RavenSettings.StoreRing.Key };
        var locale = new LocaleService(store, new NoLanguageOverride());
        await locale.InitializeAsync();
        var model = new StoreSettingsViewModel(locale, null!, null!, NullLogger<StoreSettingsViewModel>.Instance);

        model.SelectedRingIndex = (int)StoreRing.Fast;
        await model.PendingSave;

        Assert.Equal((int)StoreRing.Retail, model.SelectedRingIndex);
        Assert.Equal(StoreRing.Retail, locale.Ring);
        Assert.True(model.HasError);
    }

    [Fact]
    public async Task EarlierArchitectureFailure_DoesNotOverwriteANewerChoice()
    {
        var store = new ControlledStore();
        var gate = store.FailNextWrite();
        var architecture = new ArchitectureSelectorService(store);
        await architecture.InitializeAsync();
        var model = new ArchitectureSettingsViewModel(architecture, NullLogger<ArchitectureSettingsViewModel>.Instance);

        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("X86");
        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("ARM64");
        gate.SetResult();
        await model.PendingSave;

        Assert.Equal("ARM64", model.AllArchitectureNames[model.SelectedArchitectureIndex]);
        Assert.Equal("arm64", architecture.SelectedArchRid);
        Assert.False(model.HasError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierStorePreferenceFailure_DoesNotOverwriteANewerChoice(bool language)
    {
        var store = new ControlledStore();
        var gate = store.FailNextWrite();
        var locale = new LocaleService(store, new NoLanguageOverride());
        await locale.InitializeAsync();
        var model = new StoreSettingsViewModel(locale, null!, null!, NullLogger<StoreSettingsViewModel>.Instance);

        if (language)
        {
            model.SelectedLanguageIndex = LanguageIndex(model, Lang.ko);
            model.SelectedLanguageIndex = LanguageIndex(model, Lang.hu);
        }
        else
        {
            model.SelectedMarketIndex = MarketIndex(model, Market.GB);
            model.SelectedMarketIndex = MarketIndex(model, Market.CA);
        }
        gate.SetResult();
        await model.PendingSave;

        Assert.Equal(language ? LanguageIndex(model, Lang.hu) : MarketIndex(model, Market.CA),
            language ? model.SelectedLanguageIndex : model.SelectedMarketIndex);
        Assert.Equal(language ? (Market.US, Lang.hu) : (Market.CA, Lang.en), (locale.Market, locale.Language));
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task ArchitectureSaveRetry_AppliesTheChoiceAndClearsFeedback()
    {
        var store = new ControlledStore { FailKey = RavenSettings.PreferredArchitecture.Key };
        var architecture = new ArchitectureSelectorService(store);
        await architecture.InitializeAsync();
        var model = new ArchitectureSettingsViewModel(architecture, NullLogger<ArchitectureSettingsViewModel>.Instance);
        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("X86");
        await model.PendingSave;
        Assert.True(model.HasError);

        store.FailKey = null;
        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("X86");
        await model.PendingSave;

        Assert.Equal("x86", architecture.SelectedArchRid);
        Assert.Equal("X86", model.AllArchitectureNames[model.SelectedArchitectureIndex]);
        Assert.False(model.HasError);
        Assert.Empty(model.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorePreferenceSaveRetry_AppliesTheChoiceAndClearsFeedback(bool language)
    {
        var store = new ControlledStore { FailKey = language ? RavenSettings.Language.Key : RavenSettings.Market.Key };
        var locale = new LocaleService(store, new NoLanguageOverride());
        await locale.InitializeAsync();
        var model = new StoreSettingsViewModel(locale, null!, null!, NullLogger<StoreSettingsViewModel>.Instance);
        if (language) model.SelectedLanguageIndex = LanguageIndex(model, Lang.ko);
        else model.SelectedMarketIndex = MarketIndex(model, Market.GB);
        await model.PendingSave;
        Assert.True(model.HasError);

        store.FailKey = null;
        if (language) model.SelectedLanguageIndex = LanguageIndex(model, Lang.ko);
        else model.SelectedMarketIndex = MarketIndex(model, Market.GB);
        await model.PendingSave;

        Assert.Equal(language ? (Market.US, Lang.ko) : (Market.GB, Lang.en), (locale.Market, locale.Language));
        Assert.False(model.HasError);
        Assert.Empty(model.ErrorMessage);
        Assert.Equal(language, model.ShowRelaunchPrompt);
    }

    [Fact]
    public async Task RefreshDuringArchitectureSave_IgnoresLateFailureFeedback()
    {
        var store = new ControlledStore();
        var gate = store.FailNextWrite();
        var architecture = new ArchitectureSelectorService(store);
        await architecture.InitializeAsync();
        var model = new ArchitectureSettingsViewModel(architecture, NullLogger<ArchitectureSettingsViewModel>.Instance);
        model.SelectedArchitectureIndex = model.AllArchitectureNames.IndexOf("X86");

        model.Refresh();
        gate.SetResult();
        await model.PendingSave;

        Assert.Equal("X64", model.AllArchitectureNames[model.SelectedArchitectureIndex]);
        Assert.False(model.HasError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshDuringStorePreferenceSave_IgnoresLateFailureFeedback(bool language)
    {
        var store = new ControlledStore();
        var gate = store.FailNextWrite();
        var locale = new LocaleService(store, new NoLanguageOverride());
        await locale.InitializeAsync();
        var model = new StoreSettingsViewModel(locale, null!, null!, NullLogger<StoreSettingsViewModel>.Instance);
        if (language) model.SelectedLanguageIndex = LanguageIndex(model, Lang.ko);
        else model.SelectedMarketIndex = MarketIndex(model, Market.GB);

        model.Refresh();
        gate.SetResult();
        await model.PendingSave;

        Assert.Equal((MarketIndex(model, Market.US), LanguageIndex(model, Lang.en)),
            (model.SelectedMarketIndex, model.SelectedLanguageIndex));
        Assert.False(model.HasError);
    }

    private static int MarketIndex(StoreSettingsViewModel model, Market value) =>
        model.AllMarketNames.IndexOf(new System.Globalization.RegionInfo(value.ToString()).EnglishName);

    private static int LanguageIndex(StoreSettingsViewModel model, Lang value) =>
        model.AllLanguageNames.IndexOf(new System.Globalization.CultureInfo(value.ToString()).EnglishName);

    private sealed class NoLanguageOverride : ILanguageOverride
    {
        public void Apply(Lang language, Market market) { }
    }

    [Fact]
    public async Task NotificationSaveFailure_ShowsTheSavedChoiceAndRetryClearsFeedback()
    {
        var store = new ControlledStore { FailKey = RavenSettings.Notifications.Key };
        var notifications = new NotificationSettingsService(store);
        var model = new NotificationSettingsViewModel(notifications, NullLogger<NotificationSettingsViewModel>.Instance);

        model.AppInstalls = false;
        await model.PendingSave;
        Assert.True(model.AppInstalls);
        Assert.True(notifications.Current.AppInstalls);
        Assert.True(model.HasError);

        store.FailKey = null;
        model.AppInstalls = false;
        await model.PendingSave;
        Assert.False(notifications.Current.AppInstalls);
        Assert.True(notifications.Current.AutomaticUpdates);
        Assert.False(model.HasError);
    }

    private sealed class ControlledStore : ISettingsStore
    {
        private readonly Dictionary<string, object?> _values = new()
        {
            [RavenSettings.PreferredArchitecture.Key] = "x64",
            [RavenSettings.Market.Key] = "US",
            [RavenSettings.Language.Key] = "en",
        };
        private TaskCompletionSource? _nextWrite;
        public string? FailKey { get; set; }

        public TaskCompletionSource FailNextWrite() => _nextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> GetAsync<T>(Setting<T> setting) => Task.FromResult(
            _values.TryGetValue(setting.Key, out var value) && value is T typed ? typed : setting.Default);

        public async Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (_nextWrite is { } gate)
            {
                _nextWrite = null;
                await gate.Task;
                throw new IOException("Injected preference failure");
            }
            if (setting.Key == FailKey)
                throw new IOException("Injected preference failure");
            _values[setting.Key] = value;
        }
    }
}
