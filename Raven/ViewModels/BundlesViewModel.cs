using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Models;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>A bundle's page: its details and the apps in it.</summary>
public sealed partial class BundlesViewModel(INavigationService navigation, ILogger<BundlesViewModel> logger, ILocalizer localizer)
    : StorePageViewModel(navigation, logger, localizer)
{
    public AppInfo AppData { get; } = new();

    public ObservableCollection<Card> BundleCards { get; } = [];

    public void Load(ProductData product, StoreEdgeFDQuery bundle)
    {
        AppData.SetValues(
            product.Logo,
            product.Screenshots,
            product.RevisionId,
            product.Version,
            product.Title,
            product.PublisherName,
            product.Description,
            product.Rating,
            product.RatingCount,
            product.Size
        );

        foreach (var card in bundle.Cards)
            BundleCards.Add(card);

        if (BundleCards.Count == 0)
            Error = new LoadError(Localizer.Get("BundlesPage_Error/Text"), string.Empty, IsOffline: false, CanRetry: false);
    }

    public void Unload() => CancelOpening();
}
