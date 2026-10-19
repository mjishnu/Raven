using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Raven.Helpers;

public partial class StatusDots
{
    private sealed class State { public DotsAnimation Animation { get; } = new(); }
    private static readonly ConditionalWeakTable<TextBlock, State> States = new();
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(StatusDots), new PropertyMetadata(string.Empty, Changed));
    public static readonly DependencyProperty IsAnimatingProperty = DependencyProperty.RegisterAttached(
        "IsAnimating", typeof(bool), typeof(StatusDots), new PropertyMetadata(false, Changed));
    public static string GetText(DependencyObject target) => (string?)target.GetValue(TextProperty) ?? string.Empty;
    public static void SetText(DependencyObject target, string value) => target.SetValue(TextProperty, value);
    public static bool GetIsAnimating(DependencyObject target) => (bool)target.GetValue(IsAnimatingProperty);
    public static void SetIsAnimating(DependencyObject target, bool value) => target.SetValue(IsAnimatingProperty, value);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is TextBlock block) Refresh(block);
    }

    private static void Refresh(TextBlock block)
    {
        var state = States.GetValue(block, target =>
        {
            target.Loaded += Loaded;
            target.Unloaded += Unloaded;
            return new State();
        });
        state.Animation.Stop();
        block.Text = GetText(block);
        if (block.IsLoaded && GetIsAnimating(block)) state.Animation.Start(block, block.Text);
    }

    private static void Loaded(object sender, RoutedEventArgs args) => Refresh((TextBlock)sender);
    private static void Unloaded(object sender, RoutedEventArgs args)
    {
        if (States.TryGetValue((TextBlock)sender, out var state)) state.Animation.Stop();
    }
}
