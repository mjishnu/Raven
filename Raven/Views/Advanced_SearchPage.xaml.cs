using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class Advanced_SearchPage : Page
{
    private readonly DotsAnimation _loadingDots = new();

    public Advanced_SearchViewModel ViewModel { get; }

    public Advanced_SearchPage()
    {
        ViewModel = App.GetService<Advanced_SearchViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Reset();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Reset();
        _loadingDots.Stop();

        // Sever this transient page's x:Bind subscriptions to the singleton ViewModel,
        // which would otherwise root the page forever. Matches the MainPage/SearchPage pattern.
        Bindings.StopTracking();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Advanced_SearchViewModel.IsLoading))
            return;

        if (ViewModel.IsLoading)
            _loadingDots.Start(LoadingDotsText);
        else
            _loadingDots.Stop();
    }

    private void QueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
            ViewModel.SearchCommand.Execute(null);
    }
}
