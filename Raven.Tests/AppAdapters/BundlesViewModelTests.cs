using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class BundlesViewModelTests
{
    [Fact]
    public async Task TimeoutWithActiveToken_ShowsError()
    {
        var model = new BundlesViewModel(new Navigation(token =>
        {
            Assert.False(token.IsCancellationRequested);
            return Task.FromException(new TaskCanceledException("server timeout"));
        }), NullLogger<BundlesViewModel>.Instance, TestLocalizer.Instance);
        try
        {
            await model.OpenProductAsync("9NTEST", InstallerType.Packaged);
            Assert.Equal("AppPage_Error_LoadTitle", model.Error?.Title);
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
            NullLogger<BundlesViewModel>.Instance, TestLocalizer.Instance);
        var opening = model.OpenProductAsync("9NTEST", InstallerType.Packaged);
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
            ++calls == 1 ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask), NullLogger<BundlesViewModel>.Instance, TestLocalizer.Instance);
        try
        {
            var first = model.OpenProductAsync("9NTEST", InstallerType.Packaged);
            await model.OpenProductAsync("9NTEST", InstallerType.Packaged);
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
