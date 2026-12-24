using StoreListings.Library;

namespace Raven.Contracts.Services;

public interface INavigationService
{
    event EventHandler<NavigationChangedEventArgs>? Navigated;

    /// <summary>Fetches the product and opens its page (the bundle page for a bundle).</summary>
    /// <exception cref="OperationCanceledException">The token was cancelled before navigating.</exception>
    Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken);

    bool CanGoBack { get; }


    bool NavigateTo(string pageKey, object? parameter = null);

    bool GoBack();
    bool GoForward();
}
