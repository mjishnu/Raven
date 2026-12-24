using StoreListings.Library;

namespace Raven.Tests.Settings;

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
    public async Task StartupLanguage_SurvivesLanguageChangesAndRepeatedInitialization()
    {
        _settings.Values["AppLanguage"] = "ko";
        var service = CreateService();
        await service.InitializeAsync();
        await service.SetLanguageAsync(Lang.hu);
        await service.InitializeAsync();

        Assert.Equal(Lang.ko, service.StartupLanguage);
        Assert.Equal(Lang.hu, service.Language);
    }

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

    // Regions with no letter code come back as UN M49 numbers ("001" World, "419" Latin America),
    // which Enum.TryParse would read as enum positions.
    [Theory]
    [InlineData("001")]
    [InlineData("419")]
    public void ANumericHomeRegion_FallsBackToUs(string region) =>
        Assert.Equal(Market.US, LocaleService.MarketFromRegion(region));

    [Fact]
    public void ALetterHomeRegion_IsItsMarket() =>
        Assert.Equal(Market.GB, LocaleService.MarketFromRegion("gb"));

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
    public async Task UndefinedNumericSavedLocale_UsesDefaultsBeforeApplyingOverride()
    {
        _settings.Values["AppMarket"] = "999999";
        _settings.Values["AppLanguage"] = "999999";
        var service = CreateService();
        await service.InitializeAsync();
        Assert.Equal((Market.US, Lang.en), (service.Market, service.Language));
        Assert.Equal([(Lang.en, Market.US)], _override.Applied);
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
        Assert.Equal("Retail", _settings.Values["StoreRing"]);
    }

    [Fact]
    public async Task SetRing_SavesIt_WithoutRaisingLocaleChanged_AndInitializeRestoresIt()
    {
        var service = CreateService();
        var raised = false;
        service.LocaleChanged += (_, _) => raised = true;

        await service.SetRingAsync(StoreRing.Fast);
        Assert.Equal("Fast", _settings.Values["StoreRing"]);
        Assert.False(raised);
        Assert.Empty(_override.Applied);

        var restored = CreateService();
        await restored.InitializeAsync();
        Assert.Equal(StoreRing.Fast, restored.Ring);
    }

    [Theory]
    [InlineData("WIF")]
    [InlineData("999")]
    public async Task Initialize_WithAnUnknownSavedRing_UsesRetail(string saved)
    {
        _settings.Values["StoreRing"] = saved;
        var service = CreateService();

        await service.InitializeAsync();

        Assert.Equal(StoreRing.Retail, service.Ring);
    }

    // Card view models subscribe to LocaleChanged and touch UI state, so it must be raised on the caller's context
    // even when the settings write completes on another thread.
    [Fact]
    public async Task LocaleChanged_IsRaisedOnTheCallersContext_WhenTheSettingIsSavedOnAnotherThread()
    {
        var service = new LocaleService(new SlowSettingsStore(), _override);
        using var context = new SingleThreadContext();
        var raisedOn = new TaskCompletionSource<int>();
        service.LocaleChanged += (_, _) => raisedOn.TrySetResult(Environment.CurrentManagedThreadId);

        var callerThread = await context.RunAsync(async () =>
        {
            await service.SetMarketAsync(Market.GB);
            return Environment.CurrentManagedThreadId;
        });

        Assert.Equal(context.ThreadId, callerThread);
        Assert.Equal(context.ThreadId, await raisedOn.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>Saves on the thread pool, like the real store, which doesn't resume on the caller's context.</summary>
    private sealed class SlowSettingsStore : ISettingsStore
    {
        public Task<T> GetAsync<T>(Setting<T> setting) => Task.FromResult(setting.Default);

        public async Task SetAsync<T>(Setting<T> setting, T value) => await Task.Delay(20).ConfigureAwait(false);
    }

    /// <summary>One thread with a SynchronizationContext, like the UI thread.</summary>
    private sealed class SingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;

        public SingleThreadContext()
        {
            _thread = new Thread(Pump) { IsBackground = true };
            _thread.Start();
            ThreadId = _thread.ManagedThreadId;
        }

        public int ThreadId { get; }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task<T> RunAsync<T>(Func<Task<T>> action)
        {
            var result = new TaskCompletionSource<T>();
            Post(async _ =>
            {
                try
                {
                    result.SetResult(await action());
                }
                catch (Exception ex)
                {
                    result.SetException(ex);
                }
            }, null);
            return result.Task;
        }

        private void Pump()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Dispose() => _queue.CompleteAdding();
    }
}
