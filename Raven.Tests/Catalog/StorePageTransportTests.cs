using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using StoreListings.Library;

namespace Raven.Tests.Catalog;

public sealed class StorePageTransportTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[{\"Payload\":{\"ProductId\":\"9NOTHER\",\"Title\":\"Other app\"}}]")]
    [InlineData("[{\"Payload\":{\"Title\":\"Missing identity\"}}]")]
    [InlineData("[{\"Payload\":{\"ProductId\":null}}]")]
    [InlineData("[{\"Payload\":{\"ProductId\":\"\"}}]")]
    [InlineData("[{\"Payload\":{\"ProductId\":\" \"}}]")]
    [InlineData("[{\"Payload\":{\"ProductId\":17}}]")]
    [InlineData("[null,true,17,\"text\",[]]")]
    [InlineData("[{\"Payload\":null}]")]
    [InlineData("[{\"Payload\":[]}]")]
    [InlineData("[{\"Payload\":true}]")]
    public async Task APageWithoutTheRequestedProduct_IsAStoreFailure(string json)
    {
        using var client = Client(json);

        var result = await GetProductAsync(client, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.IsType<JsonException>(result.Exception);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task AnEmptyRequestedIdentity_CannotSelectAnUnidentifiedPayload(string productId)
    {
        using var client = Client("[{\"Payload\":{\"ProductId\":" + JsonSerializer.Serialize(productId) + "}}]");

        var result = await GetProductAsync(client, productId, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.IsType<JsonException>(result.Exception);
    }

    [Fact]
    public async Task ANumericPayloadIdentity_CannotMatchARequestedStringIdentity()
    {
        using var client = Client("[{\"Payload\":{\"ProductId\":17}}]");

        var result = await GetProductAsync(client, "17", TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.IsType<JsonException>(result.Exception);
    }

    [Theory]
    [InlineData("9NTEST")]
    [InlineData("9ntest")]
    public async Task AMatchingPayloadAmongOtherProducts_PreservesTheRequestedProduct(string responseId)
    {
        var matching = "{\"Payload\":{\"ProductId\":\"" + responseId + "\",\"Title\":\"Contoso\","
            + "\"PublisherName\":\"Contoso Ltd\",\"AverageRating\":4.5,\"RatingCount\":12,"
            + "\"Installer\":{\"Type\":\"WindowsUpdate\"},\"PackageFamilyNames\":[\"Contoso.App_abc\"],"
            + "\"Version\":\"2.0.0.0\",\"Images\":[{\"ImageType\":\"Logo\","
            + "\"Url\":\"https://example.test/logo.png\",\"Width\":300,\"Height\":300}]}}";
        using var client = Client("[{\"Payload\":{\"ProductId\":\"9NBEFORE\"}}," + matching
            + ",{\"Payload\":{\"ProductId\":\"9NAFTER\",\"Title\":\"Other app\"}}]");

        var result = await GetProductAsync(client, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(responseId, result.Value.ProductId);
        Assert.Equal("Contoso", result.Value.Title);
        Assert.Equal("Contoso Ltd", result.Value.PublisherName);
        Assert.Equal(4.5, result.Value.Rating);
        Assert.Equal(12, result.Value.RatingCount);
        Assert.Equal(InstallerType.Packaged, result.Value.InstallerType);
        Assert.Equal("Contoso.App_abc", result.Value.PackageFamilyName);
        Assert.Equal("2.0.0.0", result.Value.Version);
        Assert.Equal("https://example.test/logo.png", result.Value.Logo.Url);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("17")]
    [InlineData("\"text\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"Payload\":null}")]
    [InlineData("{\"Payload\":[]}")]
    [InlineData("{\"Payload\":17}")]
    [InlineData("{\"Payload\":{\"ProductId\":17}}")]
    public async Task MalformedSiblings_DoNotHideAMatchingProduct(string sibling)
    {
        using var client = Client("[" + sibling + ",{\"Payload\":{\"ProductId\":\"9NTEST\",\"Title\":\"Contoso\"}}]");

        var result = await GetProductAsync(client, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("9NTEST", result.Value.ProductId);
        Assert.Equal("Contoso", result.Value.Title);
    }

    [Fact]
    public async Task HttpFailures_PreserveTheExistingApiError()
    {
        using var client = new HttpClient(new ResponseHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("Unavailable"),
            })));

        var result = await GetProductAsync(client, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Contains("ServiceUnavailable", result.Exception.Message);
        Assert.Contains("Unavailable", result.Exception.Message);
    }

    [Fact]
    public async Task NetworkFailures_PreserveTheirException()
    {
        var error = new HttpRequestException("Connection lost");
        using var client = new HttpClient(new ResponseHandler((_, _) => Task.FromException<HttpResponseMessage>(error)));

        var result = await GetProductAsync(client, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Exception);
    }

    [Fact]
    public async Task Cancellation_RemainsACancellationFailure()
    {
        using var client = Client("[{\"Payload\":{\"ProductId\":\"9NTEST\"}}]");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await GetProductAsync(client, cancellationToken: cancellation.Token);

        Assert.False(result.IsSuccess);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
    }

    private static HttpClient Client(string json) => new(new ResponseHandler((_, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        })));

    private static async Task<Result<StoreEdgeFDPage>> GetProductAsync(
        HttpClient client, string productId = "9NTEST", CancellationToken cancellationToken = default)
    {
        var method = typeof(StoreEdgeFDPage).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == nameof(StoreEdgeFDPage.GetProductAsync)
                && candidate.GetParameters()[0].ParameterType == typeof(HttpClient));
        return await Assert.IsAssignableFrom<Task<Result<StoreEdgeFDPage>>>(method.Invoke(null,
            [client, productId, StoreEdgeFDArch.X64, Market.US, Lang.en, cancellationToken]));
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
