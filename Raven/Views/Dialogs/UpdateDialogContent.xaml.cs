using Microsoft.UI.Xaml.Controls;
using Raven.Services;
using Raven.ViewModels;

namespace Raven.Views.Dialogs;

public sealed partial class UpdateDialogContent : ContentDialog
{
    private readonly GitHubReleaseInfo? _release;
    public UpdateDialogViewModel ViewModel { get; }

    public UpdateDialogContent(UpdateDialogViewModel viewModel, GitHubReleaseInfo? release)
    {
        ViewModel = viewModel;
        _release = release;
        InitializeComponent();
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args) =>
        await ViewModel.PrepareAsync(_release);

    private async void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await ViewModel.PrimaryActionCommand.ExecuteAsync(null);
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        args.Cancel = ViewModel.IsDownloading;
        ViewModel.Cancel();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => Bindings.StopTracking();
}
