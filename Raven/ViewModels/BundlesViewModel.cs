using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Raven.Contracts.Services;
using Raven.Models;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>A bundle's page: its details and the apps in it.</summary>
public sealed partial class BundlesViewModel : ObservableObject
{
    private readonly INavigationService _navigationService;
    private readonly ILocalizer _localizer;

    // A newer click supersedes an in-flight product fetch; Unload cancels it.
    private CancellationTokenSource? _openCts;

    public BundlesViewModel(INavigationService navigationService, ILocalizer localizer)
    {
        _navigationService = navigationService;
        _localizer = localizer;
    }

    public AppInfo AppData { get; } = new();

    public ObservableCollection<Card> BundleCards { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsLoading { get; private set; }

    /// <summary>Shown instead of the content when the bundle is empty or an app failed to open.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible), nameof(HasError))]
    public partial string? ErrorMessage { get; private set; }

    public bool HasError => ErrorMessage is not null;

    public bool IsContentVisible => !IsLoading && ErrorMessage is null;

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
            ErrorMessage = _localizer.Get("BundlesPage_Error/Text");
    }

    public void Unload()
    {
        _openCts?.Cancel();
        _openCts?.Dispose();
        _openCts = null;
    }

    [RelayCommand]
    private async Task OpenCardAsync(Card card)
    {
        Unload();
        _openCts = new CancellationTokenSource();
        var token = _openCts.Token;

        IsLoading = true;
        try
        {
            await _navigationService.OpenProductAsync(card.ProductId, card.InstallerType, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded, or the page went away: nothing to show.
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }
}
