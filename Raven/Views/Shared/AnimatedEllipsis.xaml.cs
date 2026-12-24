using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Raven.Views.Shared;

// Only the decorative tail changes; Narrator reads the stable status once.
public sealed partial class AnimatedEllipsis : UserControl
{
    // Punctuation spaces (U+2008) are as wide as a period, so the tail never changes width.
    private static readonly string[] Tails = [".\u2008\u2008", "..\u2008", "..."];

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _frame;

    public AnimatedEllipsis()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Dots.Text = Tails[++_frame % Tails.Length];
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => _timer.Stop();
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(AnimatedEllipsis), new PropertyMetadata(string.Empty));
    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
    public static readonly DependencyProperty TextStyleProperty = DependencyProperty.Register(
        nameof(TextStyle), typeof(Style), typeof(AnimatedEllipsis), new PropertyMetadata(null));
    public Style? TextStyle
    {
        get => (Style?)GetValue(TextStyleProperty);
        set => SetValue(TextStyleProperty, value);
    }
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(AnimatedEllipsis), new PropertyMetadata(false, (owner, _) => ((AnimatedEllipsis)owner).Refresh()));
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private void Refresh()
    {
        _timer.Stop();
        Dots.Text = string.Empty;
        _frame = 0;
        if (!IsLoaded || !IsActive)
            return;
        Dots.Text = Tails[0];
        _timer.Start();
    }
}
