using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class AdvancedSearchViewModelTests
{
    [Fact]
    public async Task FailureAfterReset_DoesNotReplaceHelpWithStaleError()
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = Create(new Navigation(_ => response.Task));
        var searching = model.SearchCommand.ExecuteAsync(null);
        model.Reset();
        response.SetException(new IOException("Late lookup failure"));
        await searching;
        Assert.False(model.HasError);
        Assert.True(model.ShowInfoCards);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task Timeout_IsShownAsAnError()
    {
        var model = Create(new Navigation(_ => Task.FromException(new OperationCanceledException("server timeout"))));
        await model.SearchCommand.ExecuteAsync(null);
        Assert.True(model.HasError);
        Assert.Equal("server timeout", model.ErrorMessage);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task OwnCancellation_StaysSilent()
    {
        var model = Create(new Navigation(token => Task.Delay(Timeout.Infinite, token)));
        var searching = model.SearchCommand.ExecuteAsync(null);
        model.Reset();
        await searching;
        Assert.False(model.HasError);
        Assert.True(model.ShowInfoCards);
        Assert.False(model.IsLoading);
    }

    private static AdvancedSearchViewModel Create(INavigationService navigation) =>
        new(navigation, new TestLocale(), new StoreSearchService(), TestLocalizer.Instance) { SelectedTypeIndex = 1, Query = "9NTEST" };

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
