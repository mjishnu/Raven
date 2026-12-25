using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.ViewModels;
using Raven.Views;
using StoreListings.Library;

namespace Raven.Services;

// For more information on navigation between pages see
// https://github.com/microsoft/TemplateStudio/blob/main/docs/WinUI/navigation.md
public class NavigationService : INavigationService
{
    private readonly PageService _pageService;
    private readonly StoreCatalogService _catalog;
    private readonly ILocaleService _locale;
    private object? _lastParameterUsed;
    private Frame? _frame;

    public event EventHandler<NavigationChangedEventArgs>? Navigated;

    public void Initialize(Frame frame)
    {
        UnregisterFrameEvents();
        _frame = frame;
        RegisterFrameEvents();
    }

    public async Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken)
    {
        var product = await _catalog.ProductOrBundleAsync(
            productId,
            installerType,
            cancellationToken,
            _locale.Market,
            _locale.Language
        );

        // The token only guards the network calls; don't navigate for a caller that gave up.
        cancellationToken.ThrowIfCancellationRequested();

        if (product.IsBundle)
            _frame?.Navigate(typeof(BundlesPage), (product.ProductInfo, product.BundleInfo));
        else
            _frame?.Navigate(typeof(AppPage), product.ProductInfo);
    }

    [MemberNotNullWhen(true, nameof(_frame))]
    public bool CanGoBack => _frame?.CanGoBack == true;

    public NavigationService(PageService pageService, StoreCatalogService catalog, ILocaleService locale)
    {
        _pageService = pageService;
        _catalog = catalog;
        _locale = locale;
    }

    private void RegisterFrameEvents()
    {
        if (_frame != null)
        {
            _frame.Navigated += OnNavigated;
        }
    }

    private void UnregisterFrameEvents()
    {
        if (_frame != null)
        {
            _frame.Navigated -= OnNavigated;
        }
    }

    public bool GoBack()
    {
        if (CanGoBack)
        {
            _frame.GoBack();

            return true;
        }

        return false;
    }

    public bool GoForward()
    {
        if (_frame?.CanGoForward != true) return false;
        _frame.GoForward();
        return true;
    }

    public bool NavigateTo(string pageKey, object? parameter = null)
    {
        var pageType = _pageService.GetPageType(pageKey);

        if (
            _frame != null
            && (
                _frame.Content?.GetType() != pageType
                || pageType == typeof(MainPage)
                || pageType == typeof(SearchPage)
                || (parameter != null && !parameter.Equals(_lastParameterUsed))
            )
        )
        {
            var navigated = _frame.Navigate(pageType, parameter);
            if (navigated)
            {
                _lastParameterUsed = parameter;
            }
            return navigated;
        }
        return false;
    }

    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        if (sender is Frame frame)
        {
            _lastParameterUsed = e.Parameter;
            if (e.SourcePageType == typeof(MainPage))
                frame.BackStack.Clear();
            else if (e.NavigationMode == NavigationMode.New && frame.BackStack.LastOrDefault()?.Parameter is FailedProduct)
                frame.BackStack.RemoveAt(frame.BackStack.Count - 1);

            Navigated?.Invoke(this, new NavigationChangedEventArgs(_pageService.GetPageKey(e.SourcePageType)));
        }
    }
}
