using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class AdvancedSearchViewModelTests
{
    [Theory]
    [InlineData("https://apps.microsoft.com/detail/9WZDNCRFHVJL")]
    [InlineData("https://apps.microsoft.com/detail/9WZDNCRFHVJL/")]
    [InlineData("https://apps.microsoft.com/detail/9WZDNCRFHVJL?hl=en-US&gl=US")]
    [InlineData("https://apps.microsoft.com/detail/9WZDNCRFHVJL#reviews")]
    [InlineData("https://apps.microsoft.com/detail/9WZDNCRFHVJL/?hl=en-US#reviews")]
    [InlineData("https://apps.microsoft.com/detail/%39WZDNCRFHVJL")]
    [InlineData("https://www.microsoft.com/en-us/p/example-app/9WZDNCRFHVJL")]
    [InlineData("http://microsoft.com/store/apps/9WZDNCRFHVJL")]
    public async Task StoreUrlOpensOnlyTheDecodedProductId(string query)
    {
        var navigation = new Navigation(_ => Task.CompletedTask);
        var model = Create(navigation);
        model.SelectedTypeIndex = 0;
        model.Query = query;

        await model.SearchCommand.ExecuteAsync(null);

        Assert.Equal("9WZDNCRFHVJL", Assert.Single(navigation.OpenedProductIds));
        Assert.False(model.HasErrorMessage);
        Assert.False(model.IsLoading);
        Assert.Empty(model.Query);
    }

    [Theory]
    [InlineData("not a URL/9WZDNCRFHVJL")]
    [InlineData("/detail/9WZDNCRFHVJL")]
    [InlineData("https://apps.microsoft.com/")]
    [InlineData("https://apps.microsoft.com/#9WZDNCRFHVJL")]
    [InlineData("https://apps.microsoft.com/?productid=9WZDNCRFHVJL")]
    [InlineData("https://example.com/detail/9WZDNCRFHVJL")]
    [InlineData("https://apps.microsoft.com.example.com/detail/9WZDNCRFHVJL")]
    [InlineData("ftp://apps.microsoft.com/detail/9WZDNCRFHVJL")]
    [InlineData("https://[invalid/detail/9WZDNCRFHVJL")]
    public async Task InvalidStoreUrlShowsAnErrorWithoutOpeningAProduct(string query)
    {
        var navigation = new Navigation(_ => Task.CompletedTask);
        var model = Create(navigation);
        model.SelectedTypeIndex = 0;
        model.Query = query;

        await model.SearchCommand.ExecuteAsync(null);

        Assert.Empty(navigation.OpenedProductIds);
        Assert.True(model.HasErrorMessage);
        Assert.Equal("AdvancedSearch_Error_InvalidUrl", model.ErrorMessage);
        Assert.False(model.IsLoading);
        Assert.Equal(query, model.Query);
    }

    [Fact]
    public async Task FailureAfterReset_DoesNotReplaceHelpWithStaleError()
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = Create(new Navigation(_ => response.Task));
        var searching = model.SearchCommand.ExecuteAsync(null);
        model.Reset();
        response.SetException(new IOException("Late lookup failure"));
        await searching;
        Assert.False(model.HasErrorMessage);
        Assert.True(model.ShowInfoCards);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task Timeout_IsShownAsAnError()
    {
        var model = Create(new Navigation(_ => Task.FromException(new OperationCanceledException("server timeout"))));
        await model.SearchCommand.ExecuteAsync(null);
        Assert.True(model.HasErrorMessage);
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
        Assert.False(model.HasErrorMessage);
        Assert.True(model.ShowInfoCards);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task WithoutInternet_ShowsTheOfflineScreen_AndRetrySearchesAgain()
    {
        var attempts = 0;
        var navigation = new Navigation(_ => ++attempts == 1
            ? Task.FromException(new HttpRequestException("No such host")) : Task.CompletedTask);
        var model = Create(navigation);

        await model.SearchCommand.ExecuteAsync(null);
        Assert.True(model.Error?.IsOffline);
        Assert.False(model.HasErrorMessage);
        Assert.Equal("9NTEST", model.Query);

        await model.RetryCommand.ExecuteAsync(null);
        Assert.Equal(["9NTEST", "9NTEST"], navigation.OpenedProductIds);
        Assert.Null(model.Error);
        Assert.False(model.IsLoading);
    }

    private static AdvancedSearchViewModel Create(INavigationService navigation) =>
        new(navigation, new TestLocale(), new StoreSearchService(), NullLogger<AdvancedSearchViewModel>.Instance, TestLocalizer.Instance) { SelectedTypeIndex = 1, Query = "9NTEST" };

    private sealed class Navigation(Func<CancellationToken, Task> open) : INavigationService
    {
        public event EventHandler<NavigationChangedEventArgs>? Navigated { add { } remove { } }
        public List<string> OpenedProductIds { get; } = [];
        public bool CanGoBack => false;
        public bool NavigateTo(string pageKey, object? parameter = null) => false;
        public bool GoBack() => false;
        public bool GoForward() => false;
        public Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken)
        {
            OpenedProductIds.Add(productId);
            return open(cancellationToken);
        }
    }
}
