using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Tests.AppAdapters;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.Catalog;

public sealed class StoreQueryTransportTests
{
    public static IEnumerable<object[]> MalformedResponses()
    {
        foreach (bool recommendations in new[] { true, false })
        {
            foreach (string root in new[] { "{}", "[]", "null", "true", "17", "\"text\"" })
                yield return [recommendations, root];
            foreach (string payload in new[] { "null", "[]", "true", "17", "\"text\"" })
                yield return [recommendations, "{\"Payload\":" + payload + "}"];
            yield return [recommendations, "{\"Payload\":{}}"];
            foreach (string cards in new[] { "null", "{}", "true", "17", "\"text\"" })
                yield return [recommendations, Response(recommendations, cards)];
        }
    }

    [Theory]
    [MemberData(nameof(MalformedResponses))]
    public async Task MissingOrMalformedResultStructure_IsAStoreFailure(bool recommendations, string json)
    {
        using var client = Client(json);

        var result = await QueryAsync(client, recommendations, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.IsType<JsonException>(result.Exception);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExplicitEmptyResultArray_IsAValidEmptyPage(bool recommendations)
    {
        using var client = Client(Response(recommendations, "[]"));

        var result = await QueryAsync(client, recommendations, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Cards);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AValidResultArray_PreservesCardData(bool recommendations)
    {
        using var client = Client(Response(recommendations, OneCard));

        var result = await QueryAsync(client, recommendations, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        var card = Assert.Single(result.Value.Cards);
        Assert.Equal("9NTEST", card.ProductId);
        Assert.Equal("Contoso", card.Title);
        Assert.Equal("Free", card.DisplayPrice);
        Assert.Equal(4.5, card.AverageRating);
        Assert.Equal(InstallerType.Packaged, card.InstallerType);
        Assert.Equal("https://example.test/logo.png", card.Image.Url);
        Assert.Equal("#112233", card.Image.BackgroundColor);
        Assert.Equal(300, card.Image.Height);
        Assert.Equal(300, card.Image.Width);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HttpFailures_PreserveTheirStatus(bool recommendations)
    {
        using var client = new HttpClient(new ResponseHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));

        var result = await QueryAsync(client, recommendations, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var error = Assert.IsType<HttpRequestException>(result.Exception);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NetworkFailures_PreserveTheirException(bool recommendations)
    {
        var error = new HttpRequestException("Connection lost");
        using var client = new HttpClient(new ResponseHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(error)));

        var result = await QueryAsync(client, recommendations, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Exception);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_RemainsACancellationFailure(bool recommendations)
    {
        using var client = Client(Response(recommendations, OneCard));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await QueryAsync(client, recommendations, cancellationToken: cancellation.Token);

        Assert.False(result.IsSuccess);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MalformedInitialPage_RemainsUncachedAndRetriesOnActivation(bool recommendations)
    {
        var responses = new Queue<string>(["{}", Response(recommendations, OneCard)]);
        using var client = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(JsonResponse(responses.Dequeue()))));
        var model = new QueryCards(client, recommendations);

        await model.ActivateAsync(null, true);

        Assert.False(model.HasCachedResults);
        Assert.True(model.HasError);
        Assert.False(model.IsEmptyVisible);
        await model.ActivateAsync(null, false);

        Assert.Equal([0, 0], model.Skips);
        Assert.Single(model.Cards);
        Assert.True(model.HasCachedResults);
        Assert.False(model.HasError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MalformedNextPage_PreservesCardsAndRetriesTheSameSkip(bool recommendations)
    {
        var responses = new Queue<string>([Response(recommendations, OneCard), "{}", Response(recommendations, OneCard)]);
        using var client = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(JsonResponse(responses.Dequeue()))));
        var model = new QueryCards(client, recommendations);
        await model.LoadCardsAsync();

        await model.LoadMoreCardsAsync();

        Assert.Single(model.Cards);
        Assert.True(model.HasMoreItems);
        await model.LoadMoreCardsAsync();

        Assert.Equal([0, 1, 1], model.Skips);
        Assert.Equal(2, model.Cards.Count);
    }

    private const string OneCard = """
        [{"ProductId":"9NTEST","Title":"Contoso","DisplayPrice":"Free","AverageRating":4.5,
        "Installer":{"Type":"WindowsUpdate"},"Images":[{"Url":"https://example.test/logo.png",
        "BackgroundColor":"#112233","Height":300,"Width":300}]}]
        """;

    private static string Response(bool recommendations, string cards) =>
        "{\"Payload\":{\"" + (recommendations ? "Cards" : "SearchResults") + "\":" + cards + "}}";

    private static HttpClient Client(string json) =>
        new(new ResponseHandler((_, _) => Task.FromResult(JsonResponse(json))));

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static Task<Result<StoreEdgeFDQuery>> QueryAsync(
        HttpClient client, bool recommendations, int skip = 0, CancellationToken cancellationToken = default) =>
        recommendations
            ? StoreEdgeFDQuery.GetRecommendations(
                Category.TopFree, DeviceFamily.Desktop, Market.US, Lang.en,
                MediaTypeRecommendation.Apps, skip, 20, client, cancellationToken)
            : StoreEdgeFDQuery.GetSearchProduct(
                "Contoso", DeviceFamily.Desktop, Market.US, Lang.en,
                skip, MediaTypeSearch.All, PriceType.All, client, cancellationToken);

    [Theory]
    [InlineData("{\"code\":\"InvalidParameterValue\",\"message\":\"ProductId X is not valid\\r\\nParameter name: productId.\"}", "ProductId X is not valid")]
    [InlineData("<html>", "API Error BadRequest")]
    [InlineData("", "API Error BadRequest")]
    public async Task ProductErrorReply_GivesTheStoresMessageOrTheStatus(string body, string expected)
    {
        using var client = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body) })));

        var result = await StoreEdgeFDPage.GetProductAsync("X", StoreEdgeFDArch.X64, Market.US, Lang.en, client,
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Exception.Message);
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed partial class QueryCards(HttpClient client, bool recommendations)
        : CardListViewModel(new TestLocale(), new UnusedNavigation(), NullLogger.Instance, TestLocalizer.Instance)
    {
        public List<int> Skips { get; } = [];

        protected override async Task<IReadOnlyList<Card>> QueryAsync(Market market, Lang language, int skip, CancellationToken ct)
        {
            Skips.Add(skip);
            return (await StoreQueryTransportTests.QueryAsync(client, recommendations, skip, ct)).Value.Cards;
        }

        protected override void RefreshLocalizedFilters() { }
    }

    private sealed class UnusedNavigation : INavigationService
    {
        public event EventHandler<NavigationChangedEventArgs>? Navigated { add { } remove { } }
        public bool CanGoBack => false;
        public bool NavigateTo(string pageKey, object? parameter = null) => false;
        public bool GoBack() => false;
        public bool GoForward() => false;
        public Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
