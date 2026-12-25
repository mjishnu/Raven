using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Models;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>A page of Store content: its loading and error state, Retry, and opening a product from it.</summary>
public abstract partial class StorePageViewModel(INavigationService navigation, ILogger logger, ILocalizer localizer)
    : ObservableObject
{
    protected ILocalizer Localizer { get; } = localizer;

    private Task _minimumLoading = Task.CompletedTask;
    private CancellationTokenSource? _openCts;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsLoading { get; protected set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError), nameof(IsContentVisible))]
    public partial LoadError? Error { get; protected set; }

    public bool HasError => Error is not null;
    public bool IsContentVisible => !IsLoading && !HasError;

    /// <summary>What Retry repeats: the last thing that was loaded or opened.</summary>
    protected Func<Task> RetryAction { get; set; } = () => Task.CompletedTask;

    [RelayCommand]
    private Task RetryAsync()
    {
        // Offline, a retry fails at once; keep the loading ring up long enough to be seen.
        _minimumLoading = Task.Delay(500);
        return RetryAction();
    }

    /// <summary>Opens a product or bundle page; a newer call supersedes one still running.</summary>
    public async Task OpenProductAsync(string productId, InstallerType installerType)
    {
        _openCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _openCts = cts;
        RetryAction = () => OpenProductAsync(productId, installerType);
        Error = null;
        IsLoading = true;
        try
        {
            await navigation.OpenProductAsync(productId, installerType, cts.Token);
        }
        catch (Exception ex)
        {
            await ShowProductErrorAsync(ex, cts.Token);
        }
        finally
        {
            if (ReferenceEquals(_openCts, cts))
            {
                _openCts = null;
                IsLoading = false;
            }
        }
    }

    protected void CancelOpening()
    {
        _openCts?.Cancel();
        _openCts = null;
        IsLoading = false;
    }

    protected Task ShowProductErrorAsync(Exception error, CancellationToken cancellationToken) =>
        ShowErrorAsync(error, cancellationToken,
            Localizer.Get("AppPage_Error_LoadTitle"), Localizer.Format("AppPage_Error_LoadMessage", error.Message));

    /// <summary>Shows the failure, unless the work was cancelled.</summary>
    protected async Task ShowErrorAsync(Exception error, CancellationToken cancellationToken, string title, string subtitle = "")
    {
        if (cancellationToken.IsCancellationRequested)
            return;
        await _minimumLoading;
        if (cancellationToken.IsCancellationRequested)
            return;

        Error = LoadError.From(error, Localizer, title, subtitle);
        if (!Error.IsOffline)
            logger.LogError(error, "Failed to load Store content");
    }
}
