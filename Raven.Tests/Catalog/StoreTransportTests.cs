using System.Net;
using System.Reflection;
using System.Text;
using StoreListings.Library;

namespace Raven.Tests.Catalog;

public sealed class StoreTransportTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"Payload\":null}")]
    [InlineData("{\"Payload\":{}}")]
    [InlineData("{\"Payload\":{\"Products\":null}}")]
    [InlineData("{\"Payload\":{\"Products\":{}}}")]
    [InlineData("{\"Payload\":{\"Products\":[{}]}}")]
    [InlineData("{\"Payload\":{\"Products\":[{\"ProductId\":\" \"}]}}")]
    [InlineData("{\"Payload\":{\"Products\":[null]}}")]
    public async Task MissingOrMalformedProducts_IsAStoreFailure(string json)
    {
        var result = await GetProductsAsync(json);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Exception);
    }

    [Fact]
    public async Task AnExplicitEmptyProductList_IsAValidLookupWithNoMatches()
    {
        var result = await GetProductsAsync("{\"Payload\":{\"Products\":[]}}");

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value);
    }

    [Fact]
    public async Task AValidProductList_PreservesItsFamilyIdentity()
    {
        var result = await GetProductsAsync("""
            {"Payload":{"Products":[{"ProductId":"9NTEST","Title":"Contoso","InstallerType":"WindowsUpdate",
            "PackageFamilyNames":["Contoso.App_abc"]}]}}
            """);

        Assert.True(result.IsSuccess);
        var product = Assert.Single(result.Value);
        Assert.Equal("9NTEST", product.ProductId);
        Assert.Equal("Contoso.App_abc", product.PackageFamilyName);
    }

    [Fact]
    public void StoreHandlers_UsePlatformCertificateValidation()
    {
        var helpers = typeof(StoreEdgeFDProduct).Assembly.GetType("StoreListings.Library.Internal.Helpers")!;
        using var handler = Assert.IsType<SocketsHttpHandler>(helpers.GetMethod("CreateHandler", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null));

        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(handler.SslOptions.CertificateChainPolicy);
    }

    private static async Task<Result<List<StoreEdgeFDProduct>>> GetProductsAsync(string json)
    {
        using var client = new HttpClient(new ResponseHandler(json));
        var method = typeof(StoreEdgeFDProduct).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == nameof(StoreEdgeFDProduct.GetProductsByIdTypeAsync)
                && candidate.GetParameters()[0].ParameterType == typeof(HttpClient));
        var operation = Assert.IsAssignableFrom<Task<Result<List<StoreEdgeFDProduct>>>>(method.Invoke(null,
            [client, new List<string> { "Contoso.App_abc" }, StoreIdType.PackageFamilyName, DeviceFamily.Desktop,
                Market.US, Lang.en, TestContext.Current.CancellationToken]));
        return await operation;
    }

    private sealed class ResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
