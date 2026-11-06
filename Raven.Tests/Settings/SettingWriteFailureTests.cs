using StoreListings.Library;

namespace Raven.Tests.Settings;

public sealed class SettingWriteFailureTests
{
    [Fact]
    public async Task RapidArchitectureChanges_PreserveTheLastChoiceWhileAnEarlierWriteIsPending()
    {
        var store = new GatedStore();
        var service = new ArchitectureSelectorService(store);
        await service.InitializeAsync();
        var first = service.SetSelectedArchitectureAsync(StoreEdgeFDArch.X86);
        await store.Started.Task;
        var last = service.SetSelectedArchitectureAsync(StoreEdgeFDArch.X64);
        try { Assert.False(last.IsCompleted); }
        finally { store.Release.SetResult(); }
        await Task.WhenAll(first, last);
        Assert.Equal("x64", service.SelectedArchRid);
        Assert.Equal("x64", await store.GetAsync(RavenSettings.PreferredArchitecture));
    }

    [Fact]
    public async Task FailedLocaleWrites_KeepActiveLocaleAndDoNotPublishChanges()
    {
        var settings = new FailingStore();
        settings.Values[RavenSettings.Market.Key] = "GB";
        settings.Values[RavenSettings.Language.Key] = "ko";
        var languageOverride = new RecordingLanguageOverride();
        var service = new LocaleService(settings, languageOverride);
        await service.InitializeAsync();
        var changed = 0;
        service.LocaleChanged += (_, _) => changed++;
        settings.FailKey = RavenSettings.Market.Key;
        await Assert.ThrowsAsync<IOException>(() => service.SetMarketAsync(Market.US));
        settings.FailKey = RavenSettings.Language.Key;
        await Assert.ThrowsAsync<IOException>(() => service.SetLanguageAsync(Lang.en));

        Assert.Equal((Market.GB, Lang.ko), (service.Market, service.Language));
        Assert.Equal(0, changed);
        Assert.Single(languageOverride.Applied);
    }

    [Fact]
    public async Task PartiallyFailedLocaleReset_ReportsOnlySuccessfullyPersistedValues()
    {
        var settings = new FailingStore();
        settings.Values[RavenSettings.Market.Key] = "GB";
        settings.Values[RavenSettings.Language.Key] = "ko";
        var service = new LocaleService(settings, new RecordingLanguageOverride());
        await service.InitializeAsync();
        settings.FailKey = RavenSettings.Language.Key;

        await Assert.ThrowsAsync<IOException>(service.ResetToDefaultAsync);

        Assert.Equal(LocaleService.DetectMarketFromSystem(), service.Market);
        Assert.Equal(Lang.ko, service.Language);
        Assert.Equal(service.Market.ToString(), await settings.GetAsync(RavenSettings.Market));
        Assert.Equal("ko", await settings.GetAsync(RavenSettings.Language));
    }

    [Fact]
    public async Task FailedArchitectureSave_DoesNotChangeActiveArchitecture()
    {
        var settings = new FailingStore();
        settings.Values[RavenSettings.PreferredArchitecture.Key] = "arm64";
        var service = new ArchitectureSelectorService(settings);
        await service.InitializeAsync();
        settings.FailKey = RavenSettings.PreferredArchitecture.Key;

        await Assert.ThrowsAsync<IOException>(() => service.SetSelectedArchitectureAsync(StoreEdgeFDArch.X86));

        Assert.Equal("arm64", service.SelectedArchRid);
        Assert.Equal("arm64", await settings.GetAsync(RavenSettings.PreferredArchitecture));
    }

    private sealed class FailingStore : ISettingsStore
    {
        public Dictionary<string, object?> Values { get; } = [];
        public string? FailKey { get; set; }
        public Task<T> GetAsync<T>(Setting<T> setting) =>
            Task.FromResult(Values.TryGetValue(setting.Key, out var value) && value is T typed ? typed : setting.Default);
        public Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (setting.Key == FailKey)
                return Task.FromException(new IOException("Injected preference failure"));
            Values[setting.Key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class GatedStore : ISettingsStore
    {
        private string _value = "x64";
        private bool _first = true;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<T> GetAsync<T>(Setting<T> setting) => Task.FromResult((T)(object)_value);
        public async Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (_first)
            {
                _first = false;
                Started.SetResult();
                await Release.Task;
            }
            _value = (string)(object)value!;
        }
    }
}
