using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.Views.Shared;

public sealed partial class CardTile : UserControl
{
    private SpringVector3NaturalMotionAnimation? _hover;
    public event RoutedEventHandler? Invoked;

    public CardTile() => InitializeComponent();

    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(
        nameof(Card), typeof(Card), typeof(CardTile), new PropertyMetadata(null));
    public Card Card
    {
        get => (Card)GetValue(CardProperty);
        set => SetValue(CardProperty, value);
    }

    private void OpenCardButton_Click(object sender, RoutedEventArgs e) => Invoked?.Invoke(this, e);
    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        HoverAnimation.ScaleUp(sender, ref _hover, ElementCompositionPreview.GetElementVisual(this).Compositor);
    private void Card_PointerExited(object sender, PointerRoutedEventArgs e) =>
        HoverAnimation.ScaleDown(sender, ref _hover, ElementCompositionPreview.GetElementVisual(this).Compositor);
}
