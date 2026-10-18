using System.Collections.Concurrent;
using Raven.Models;
using Raven.Helpers;

// Only the UI/persistence boundary is substituted. The adapters and observable models
// are linked from Raven, so these tests execute the production ordering and subscriptions.
namespace Microsoft.UI.Dispatching
{
    public sealed class DispatcherQueue
    {
        private readonly ConcurrentQueue<Action> _pending = new();
        private int _uiThreadId;
        public bool HasThreadAccess => Environment.CurrentManagedThreadId == _uiThreadId;

        public bool TryEnqueue(Action action)
        {
            _pending.Enqueue(action);
            return true;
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

namespace Raven.Helpers
{
    public sealed class DownloadItemStatusAnimator(Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        public void Start(DownloadItem item, string text) => dispatcher.RunOnUIThread(() => item.StatusTextOverride = text);
        public void UpdateBase(DownloadItem item, string text) => dispatcher.RunOnUIThread(() => item.StatusTextOverride = text);
        public void Stop(DownloadItem? item) { }
    }

    public static class ResourceExtensions
    {
        public static string GetLocalized(this string key) => key;
        public static string GetLocalizedFormat(this string key, params object[] args) => key;
    }

    public static class InstallErrorMessages
    {
        public static string GetFriendlyErrorMessage(Exception error) => error.Message;
    }
}

namespace Raven.Contracts.Services
{
    public interface INavigationService
    {
        bool NavigateTo(string pageKey, object? parameter = null) => false;
        Task OpenProductAsync(string productId, StoreListings.Library.InstallerType installerType, CancellationToken cancellationToken);
    }
}

namespace Microsoft.UI.Xaml.Controls
{
    public sealed class TextBlock
    {
        public string Text { get; set; } = string.Empty;
    }
}

namespace Raven.ViewModels
{
    public sealed class AppViewModel { }
}

namespace Raven.Core.Tests.AppAdapters
{
    internal sealed class TestLocale : ILocaleService
    {
        public StoreListings.Library.Market Market => StoreListings.Library.Market.US;
        public StoreListings.Library.Lang Language => StoreListings.Library.Lang.en;
        public event EventHandler? LocaleChanged;
        public void ChangeLocale() => LocaleChanged?.Invoke(this, EventArgs.Empty);
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetMarketAsync(StoreListings.Library.Market market) => Task.CompletedTask;
        public Task SetLanguageAsync(StoreListings.Library.Lang language) => Task.CompletedTask;
        public Task ResetToDefaultAsync() => Task.CompletedTask;
    }
}
