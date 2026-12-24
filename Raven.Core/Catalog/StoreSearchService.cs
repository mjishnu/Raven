using StoreListings.Library;

namespace Raven.Core.Catalog;

/// <summary>
/// The app's one seam for browsing the Store: recommendation lists, search, search suggestions and
/// product-ID lookups. Every method throws the underlying exception when the Store query fails.
/// </summary>
public sealed class StoreSearchService
{
    public async Task<IReadOnlyList<Card>> GetRecommendationsAsync(
        Category category,
        MediaTypeRecommendation mediaType,
        Market market,
        Lang language,
        int skip,
        CancellationToken cancellationToken
    ) =>
        Unwrap(await StoreEdgeFDQuery.GetRecommendations(
            category,
            DeviceFamily.Desktop,
            market,
            language,
            mediaType,
            skip,
            cancellationToken: cancellationToken
        ).ConfigureAwait(false)).Cards;

    public async Task<IReadOnlyList<Card>> SearchAsync(
        string query,
        MediaTypeSearch mediaType,
        PriceType price,
        Market market,
        Lang language,
        int skip,
        CancellationToken cancellationToken
    ) =>
        Unwrap(await StoreEdgeFDQuery.GetSearchProduct(
            EscapeQuery(query),
            DeviceFamily.Desktop,
            market,
            language,
            skip,
            mediaType,
            price,
            cancellationToken: cancellationToken
        ).ConfigureAwait(false)).Cards;

    public async Task<StoreEdgeFDSuggestions> GetSuggestionsAsync(
        string query,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    ) =>
        Unwrap(await StoreEdgeFDSuggestions.GetSearchSuggestion(
            EscapeQuery(query), DeviceFamily.Desktop, market, language, cancellationToken).ConfigureAwait(false));

    /// <returns>The product's ID, or null when the Store knows no product with that package family name.</returns>
    public async Task<string?> FindProductIdByPackageFamilyNameAsync(
        string packageFamilyName,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        var products = Unwrap(await StoreEdgeFDProduct.GetProductsByIdTypeAsync(
            [packageFamilyName],
            StoreIdType.PackageFamilyName,
            DeviceFamily.Desktop,
            market,
            language,
            cancellationToken: cancellationToken
        ).ConfigureAwait(false));

        return products.Count > 0 ? products[0].ProductId : null;
    }

    // StoreListings interpolates query text raw into URLs; escape exactly once at this boundary.
    internal static string EscapeQuery(string query) => Uri.EscapeDataString(query);

    private static T Unwrap<T>(Result<T> result) => result.IsSuccess ? result.Value : throw result.Exception;
}
