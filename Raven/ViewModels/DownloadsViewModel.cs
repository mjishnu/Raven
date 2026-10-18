using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Raven.Contracts.Services;
using Raven.Models;
using Raven.Services;

namespace Raven.ViewModels;

public partial class DownloadsViewModel : ObservableObject
{
    private readonly INavigationService _navigationService;
    private readonly DownloadManagerService _downloads;

    public DownloadsViewModel(INavigationService navigationService, DownloadManagerService downloads)
    {
        _navigationService = navigationService;
        _downloads = downloads;
    }

    public ObservableCollection<DownloadItem> Downloads => _downloads.Downloads;

    // AppPage fetches the product itself when the item has no product info.
    [RelayCommand]
    private void OpenApp(DownloadItem item) => _navigationService.NavigateTo(typeof(AppViewModel).FullName!, item);

    [RelayCommand]
    private void Cancel(string productId) => _downloads.CancelDownload(productId);

    [RelayCommand]
    private void Remove(string productId) => _downloads.RemoveDownload(productId);

    [RelayCommand]
    private void OpenDownloadsFolder()
    {
        var folder = DownloadManagerService.GetDownloadsRootFolder();
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }
}
