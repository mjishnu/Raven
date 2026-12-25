using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class CardListViewModelTests
{
    // Each query takes the next response; Skips records which pages were asked for.
    private sealed partial class TestCards(TestLocale? locale = null, TestNavigation? navigation = null)
        : CardListViewModel(locale ?? new TestLocale(), navigation ?? new TestNavigation(), NullLogger.Instance, TestLocalizer.Instance)
    {
        public List<int> Skips { get; } = [];
        public List<(int, int)> QueriedFilters { get; } = [];
        public Queue<Task<IReadOnlyList<Card>>> Responses { get; } = [];

        protected override Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct)
        {
            Skips.Add(skip);
            QueriedFilters.Add((AppliedFilter1Index, AppliedFilter2Index));
            return Responses.Dequeue();
        }

        protected override void RefreshLocalizedFilters() { }
    }

    private sealed class TestNavigation : INavigationService
    {
        public event EventHandler<NavigationChangedEventArgs>? Navigated { add { } remove { } }
        public bool CanGoBack => false;
        public bool NavigateTo(string pageKey, object? parameter = null) => false;
        public bool GoBack() => false;
        public bool GoForward() => false;

        public Func<CancellationToken, Task> Open { get; init; } = _ => Task.CompletedTask;

        public Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken) =>
            Open(cancellationToken);
    }

    private static TaskCompletionSource<IReadOnlyList<Card>> Pending() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<IReadOnlyList<Card>> Failure(Exception error) => Task.FromException<IReadOnlyList<Card>>(error);

    [Fact]
    public async Task Paging_AdvancesByTheReceivedCardCount_AndStopsOnEmpty()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Task.FromResult<IReadOnlyList<Card>>(Enumerable.Repeat(OneCard()[0], 20).ToArray()));
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(Task.FromResult<IReadOnlyList<Card>>([]));
        await model.LoadCardsAsync();
        await model.LoadMoreCardsAsync();
        await model.LoadMoreCardsAsync();
        await model.LoadMoreCardsAsync();
        Assert.Equal([0, 20, 21], model.Skips);
        Assert.False(model.HasMoreItems);
        Assert.Equal(21, model.Cards.Count);
    }

    private static IReadOnlyList<Card> OneCard() =>
        [new("9NTEST", "Contoso", "Free", 4.5, InstallerType.Packaged, new Image("", "Transparent", 0, 0))];

    [Fact]
    public async Task UnappliedFilterChoices_DoNotChangePagination_AndAreDiscardedOnReturn()
    {
        var model = new TestCards();
        model.SetFilters(1, 2);
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        await model.ActivateAsync(null, true);
        model.SetFilters(0, 0);
        await model.LoadMoreCardsAsync();
        await model.ActivateAsync(null, false);
        Assert.Equal([(1, 2), (1, 2)], model.QueriedFilters);
        Assert.Equal((1, 2), (model.Filter1Index, model.Filter2Index));
    }

    [Fact]
    public async Task Activation_KeepsCachedFiltersAndScroll_AndLoadsAfterInvalidation()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.SetFilters(1, 2);
        await model.ActivateAsync(null, true);
        model.FirstVisibleIndex = 25;

        await model.ActivateAsync(null, false);

        Assert.Equal([0], model.Skips);
        Assert.Equal((1, 2, 25), (model.Filter1Index, model.Filter2Index, model.FirstVisibleIndex));
        model.HasCachedResults = false;
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        await model.ActivateAsync(null, true);
        Assert.Equal([0, 0], model.Skips);
    }

    [Fact]
    public async Task LoadFailure_IsHandledByTheViewModel()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Failure(new HttpRequestException("Offline")));

        var error = await Record.ExceptionAsync(model.LoadCardsAsync);

        Assert.Null(error);
        Assert.False(model.IsLoading);
        Assert.True(model.Error?.IsOffline);
        Assert.Equal("Network_Offline/Title", model.Error?.Title);
        Assert.Equal("Network_Offline/Subtitle", model.Error?.Subtitle);
    }

    [Fact]
    public async Task LeavingAfterAFailure_ClearsTheError()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Failure(new InvalidOperationException("Store error")));
        await model.LoadCardsAsync();
        Assert.False(model.Error?.IsOffline);
        Assert.Equal("CardView_Error_LoadFailed", model.Error?.Title);

        model.CancelPendingWork();

        Assert.False(model.HasError);
    }

    [Fact]
    public async Task LeavingThePage_IgnoresALateLoadFailure()
    {
        var model = new TestCards();
        var pending = Pending();
        model.Responses.Enqueue(pending.Task);
        var loading = model.LoadCardsAsync();
        Assert.True(model.IsLoading);

        model.CancelPendingWork();
        pending.SetException(new IOException("Old request failed"));
        await loading;

        Assert.False(model.IsLoading);
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task LateFailureOfAnOlderLoad_LeavesTheNewerLoadInCharge()
    {
        var model = new TestCards();
        var older = Pending();
        var newer = Pending();
        model.Responses.Enqueue(older.Task);
        model.Responses.Enqueue(newer.Task);

        var first = model.LoadCardsAsync();
        var second = model.LoadCardsAsync();
        older.SetException(new IOException("Old request failed"));
        await first;

        Assert.True(model.IsLoading);
        Assert.False(model.HasError);

        newer.SetResult(OneCard());
        await second;

        Assert.False(model.IsLoading);
        Assert.Single(model.Cards);
    }

    [Fact]
    public async Task CancelledPagination_RetriesTheSamePage()
    {
        var model = new TestCards();
        var pending = Pending();
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(pending.Task);
        model.Responses.Enqueue(Task.FromResult<IReadOnlyList<Card>>([]));
        await model.LoadCardsAsync();

        var more = model.LoadMoreCardsAsync();
        model.CancelPendingWork();
        pending.SetResult(OneCard());
        await more;
        await model.LoadMoreCardsAsync();

        Assert.Equal([0, 1, 1], model.Skips);
        Assert.Single(model.Cards);
    }

    [Fact]
    public async Task FailedPagination_RetriesTheSamePage()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(Failure(new IOException("Page failed")));
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        await model.LoadCardsAsync();

        await model.LoadMoreCardsAsync();
        await model.LoadMoreCardsAsync();

        Assert.Equal([0, 1, 1], model.Skips);
        Assert.Equal(2, model.Cards.Count);
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task CancelledRefresh_DoesNotAdvertiseAnEmptyCacheAsComplete()
    {
        var model = new TestCards();
        var pending = Pending();
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(pending.Task);
        await model.LoadCardsAsync();
        Assert.True(model.HasCachedResults);

        var refresh = model.LoadCardsAsync();
        model.CancelPendingWork();
        pending.SetResult(OneCard());
        await refresh;

        Assert.False(model.HasCachedResults);
        Assert.Empty(model.Cards);
    }

    [Fact]
    public async Task LocaleChange_CancelsPendingWork_AndForgetsTheCache()
    {
        var locale = new TestLocale();
        var model = new TestCards(locale);
        var pending = Pending();
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        model.Responses.Enqueue(pending.Task);
        await model.LoadCardsAsync();
        model.SetFilters(1, 2);

        var more = model.LoadMoreCardsAsync();
        locale.ChangeLocale();
        pending.SetResult(OneCard());
        await more;

        Assert.False(model.IsBusy);
        Assert.Empty(model.Cards);
        Assert.False(model.HasCachedResults);
        Assert.Equal((0, 0), (model.Filter1Index, model.Filter2Index));
    }

    [Fact]
    public async Task LeavingWhileAProductOpens_StaysSilent()
    {
        var model = new TestCards(navigation: new TestNavigation { Open = ct => Task.Delay(Timeout.Infinite, ct) });
        var opening = model.OpenProductAsync("9NTEST", InstallerType.Packaged);
        Assert.True(model.IsLoading);

        model.CancelPendingWork();
        await opening;

        Assert.False(model.IsLoading);
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task FailedProductOpen_ShowsTheError()
    {
        var model = new TestCards(navigation: new TestNavigation
        {
            Open = _ => Task.FromException(new InvalidOperationException("Not found")),
        });

        await model.OpenProductAsync("9NTEST", InstallerType.Packaged);

        Assert.False(model.IsLoading);
        Assert.Equal("AppPage_Error_LoadTitle", model.Error?.Title);
    }

    [Fact]
    public async Task RetryAfterAFailedLoad_LoadsTheCards()
    {
        var model = new TestCards();
        model.Responses.Enqueue(Task.FromException<IReadOnlyList<Card>>(new HttpRequestException("No such host")));
        model.Responses.Enqueue(Task.FromResult(OneCard()));
        await model.LoadCardsAsync();
        Assert.True(model.Error?.IsOffline);

        await model.RetryCommand.ExecuteAsync(null);

        Assert.False(model.HasError);
        Assert.Single(model.Cards);
    }

    [Fact]
    public async Task RetryAfterAFailedOpen_OpensTheProductAgain()
    {
        var opens = 0;
        var model = new TestCards(navigation: new TestNavigation
        {
            Open = _ => ++opens == 1 ? Task.FromException(new HttpRequestException("No such host")) : Task.CompletedTask,
        });
        await model.OpenProductAsync("9NTEST", InstallerType.Packaged);
        Assert.True(model.Error?.IsOffline);

        await model.RetryCommand.ExecuteAsync(null);

        Assert.Equal(2, opens);
        Assert.False(model.HasError);
        Assert.Empty(model.Skips);
    }
}
