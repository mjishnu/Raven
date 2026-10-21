using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class BundlesViewModelTests
{
    private static Card AppCard => new("9NTEST", "Contoso", null, null,
        InstallerType.Packaged, new Image(string.Empty, "Transparent", 0, 0));

    [Fact]
    public async Task TimeoutWithActiveToken_ShowsError()
    {
        var model = new BundlesViewModel(new Navigation(token =>
        {
            Assert.False(token.IsCancellationRequested);
            return Task.FromException(new TaskCanceledException("server timeout"));
        }), TestLocalizer.Instance);
        try
        {
            await model.OpenCardCommand.ExecuteAsync(AppCard);
            Assert.Equal("server timeout", model.ErrorMessage);
            Assert.True(model.HasError);
            Assert.False(model.IsContentVisible);
            Assert.False(model.IsLoading);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task UnloadCancellation_StaysSilentAfterTokenSourceIsCleared()
    {
        var model = new BundlesViewModel(new Navigation(token => Task.Delay(Timeout.Infinite, token)),
            TestLocalizer.Instance);
        var opening = model.OpenCardCommand.ExecuteAsync(AppCard);
        Assert.True(model.IsLoading);
        model.Unload();
        await opening;

        Assert.False(model.HasError);
        Assert.True(model.IsContentVisible);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task SupersededOpening_StaysSilent()
    {
        int calls = 0;
        var model = new BundlesViewModel(new Navigation(token =>
            ++calls == 1 ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask), TestLocalizer.Instance);
        try
        {
            var first = model.OpenCardCommand.ExecuteAsync(AppCard);
            await model.OpenCardCommand.ExecuteAsync(AppCard);
            await first;

            Assert.False(model.HasError);
            Assert.True(model.IsContentVisible);
            Assert.False(model.IsLoading);
        }
        finally { model.Unload(); }
    }

    private sealed class Navigation(Func<CancellationToken, Task> open) : INavigationService
    {
        public event EventHandler<NavigationChangedEventArgs>? Navigated { add { } remove { } }
        public bool CanGoBack => false;
        public bool NavigateTo(string pageKey, object? parameter = null) => false;
        public bool GoBack() => false;
        public bool GoForward() => false;
        public Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken) => open(cancellationToken);
    }
}
