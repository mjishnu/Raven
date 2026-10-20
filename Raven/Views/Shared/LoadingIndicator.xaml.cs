using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Raven.Views.Shared;

public sealed partial class LoadingIndicator : UserControl
{
    public LoadingIndicator() => InitializeComponent();

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(LoadingIndicator), new PropertyMetadata(string.Empty));
    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(LoadingIndicator), new PropertyMetadata(false));
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }
}
