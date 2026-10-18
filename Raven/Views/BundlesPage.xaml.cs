using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using StoreListings.Library;
using Raven.Helpers;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class BundlesPage : Page
{
    private readonly Compositor _compositor;
    private SpringVector3NaturalMotionAnimation? _springAnimation;

    public BundlesViewModel ViewModel { get; }

    public BundlesPage()
    {
        ViewModel = App.GetService<BundlesViewModel>();
        _compositor = App.MainWindow.Compositor;
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is (ProductData product, StoreEdgeFDQuery bundle))
            ViewModel.Load(product, bundle);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // An in-flight card fetch would root this page and then navigate from it.
        ViewModel.Unload();
    }

    private void Card_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Card card })
            ViewModel.OpenCardCommand.Execute(card);
    }

    private void element_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        HoverAnimation.ScaleUp(sender, ref _springAnimation, _compositor);

    private void element_PointerExited(object sender, PointerRoutedEventArgs e) =>
        HoverAnimation.ScaleDown(sender, ref _springAnimation, _compositor);
}
