using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using StoreListings.Library;

namespace Raven.Tests.Catalog;

public sealed class DcatIdentityTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("\"9OTHER\"")]
    [InlineData("\"\"")]
    [InlineData("\" \"")]
    [InlineData("null")]
    [InlineData("17")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task MissingOrDifferentProductIdentity_IsRejectedBeforeCreatingPackages(string? identityJson)
    {
        using var client = Client(ProductResponse(identityJson));

        var result = await QueryAsync(client, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.IsType<JsonException>(result.Exception);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"Product\":null}")]
    [InlineData("{\"Product\":[]}")]
    public async Task MissingProductObject_IsAStoreFailure(string json)
    {
        using var client = Client(json);

        var result = await QueryAsync(client, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
    }

    [Theory]
    [InlineData("9REQUESTED")]
    [InlineData("9requested")]
    public async Task MatchingIdentity_PreservesTheCatalogProduct(string identity)
    {
        using var client = Client(ProductResponse(JsonSerializer.Serialize(identity)));

        var result = await QueryAsync(client, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        var product = ProductData.FromDCAT(Assert.Single(result.Value));
        Assert.Equal(identity, product.ProductId);
        Assert.Equal("Contoso", product.Title);
        Assert.Equal("Contoso_family", product.PackageFamilyName);
        Assert.True(product.IsBundle);
    }

    [Fact]
    public async Task TransportFailure_RemainsAFailure()
    {
        var error = new HttpRequestException("Disconnected");
        using var client = new HttpClient(new Handler((_, _) => Task.FromException<HttpResponseMessage>(error)));

        var result = await QueryAsync(client, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Exception);
    }

    [Fact]
    public async Task Cancellation_RemainsACancellationFailure()
    {
        using var client = Client(ProductResponse("\"9REQUESTED\""));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        var result = await QueryAsync(client, cancellation.Token);

        Assert.False(result.IsSuccess);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
    }

    private static string ProductResponse(string? identityJson) =>
        "{\"Product\":{" + (identityJson is null ? "" : "\"ProductId\":" + identityJson + ",") +
        """
        "Properties":{"PackageFamilyName":"Contoso_family","PackageIdentityName":"Contoso.App"},
        "LocalizedProperties":[{"ProductTitle":"Contoso","PublisherName":"Publisher","Description":"App","Images":[]}],
        "MarketProperties":[],
        "DisplaySkuAvailabilities":[{"Sku":{"Properties":{"IsBundle":true}}}]
        }}
        """;

    private static HttpClient Client(string json) => new(new Handler((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") })));

    private static async Task<Result<IEnumerable<DCATPackage>>> QueryAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var method = typeof(DCATPackage).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == nameof(DCATPackage.GetPackagesAsync)
                && candidate.GetParameters()[0].ParameterType == typeof(HttpClient));
        var operation = Assert.IsAssignableFrom<Task<Result<IEnumerable<DCATPackage>>>>(method.Invoke(null,
            [client, "9REQUESTED", Market.US, Lang.en, true, cancellationToken]));
        return await operation;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
