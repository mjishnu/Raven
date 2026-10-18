using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StoreListings.Library;

namespace Raven.Contracts.Services;

public interface INavigationService
{
    event NavigatedEventHandler Navigated;

    /// <summary>Fetches the product and opens its page (the bundle page for a bundle).</summary>
    /// <exception cref="OperationCanceledException">The token was cancelled before navigating.</exception>
    Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken);

    bool CanGoBack { get; }

    Frame? Frame { get; set; }

    bool NavigateTo(string pageKey, object? parameter = null);

    bool GoBack();
}
