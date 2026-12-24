using System.Collections.Concurrent;

// Only the UI/persistence boundary is substituted. The adapters and observable models
// are linked from Raven, so these tests execute the production ordering and subscriptions.
namespace Raven.Tests.AppAdapters
{
    public sealed class TestUiDispatcher : Raven.Contracts.Services.IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _pending = new();
        private int _uiThreadId;
        public bool HasThreadAccess => Environment.CurrentManagedThreadId == _uiThreadId;

        public void RunOnUIThread(Action action)
        {
            if (HasThreadAccess) action();
            else _pending.Enqueue(action);
        }

        public void Execute(Action action)
        {
            var previous = _uiThreadId;
            _uiThreadId = Environment.CurrentManagedThreadId;
            try
            {
                action();
            }
            finally
            {
                _uiThreadId = previous;
            }
        }
        public void Drain() => Execute(() =>
        {
            while (_pending.TryDequeue(out var action))
                action();
        });
    }
}

namespace Raven.Tests.AppAdapters
{
    internal sealed class TestLocale : ILocaleService
    {
        public StoreListings.Library.Market Market => StoreListings.Library.Market.US;
        public StoreListings.Library.Lang Language => StoreListings.Library.Lang.en;
        public StoreListings.Library.Lang StartupLanguage => StoreListings.Library.Lang.en;
        public StoreRing Ring => StoreRing.Retail;
        public event EventHandler? LocaleChanged;
        public void ChangeLocale() => LocaleChanged?.Invoke(this, EventArgs.Empty);
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetMarketAsync(StoreListings.Library.Market market) => Task.CompletedTask;
        public Task SetLanguageAsync(StoreListings.Library.Lang language) => Task.CompletedTask;
        public Task SetRingAsync(StoreRing ring) => Task.CompletedTask;
        public Task ResetToDefaultAsync() => Task.CompletedTask;
    }
}

namespace Raven.Tests.AppAdapters
{
    internal static class TestBackgroundWork
    {
        /// <summary>A real BackgroundWork over in-memory downloads whose pass host never runs a pass.</summary>
        public static Raven.Services.BackgroundWork Create(TestUiDispatcher dispatcher, out Raven.Services.DownloadManagerService downloads)
        {
            downloads = new(dispatcher, new MemoryDownloadListStore(), MemoryDownloadListStore.DownloaderOptions,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Raven.Services.DownloadManagerService>.Instance,
                TimeProvider.System, TestLocalizer.Instance);
            var passes = new Raven.Services.AutoUpdatePassHost(null!, _ => { }, TestLocalizer.Instance, () => true,
                new NotificationSettingsService(new Settings.MemorySettingsStore()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Raven.Services.AutoUpdatePassHost>.Instance);
            return new(downloads, passes, dispatcher);
        }

        public static Raven.Services.BackgroundWork Idle() => Create(new TestUiDispatcher(), out _);
    }
}
