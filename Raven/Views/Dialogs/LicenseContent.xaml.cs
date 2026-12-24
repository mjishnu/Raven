using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Raven.Views.Dialogs;

public sealed partial class LicenseContent : UserControl
{
    // Room for the dialog's title, buttons and padding, plus a margin above and below it.
    private const double DialogChromeAndMargin = 280;
    private const double MinTextHeight = 160;

    private XamlRoot? _root;

    public LicenseContent(string text)
    {
        InitializeComponent();
        LicenseText.Text = text;
        Loaded += (_, _) =>
        {
            _root = XamlRoot;
            _root.Changed -= XamlRoot_Changed;
            _root.Changed += XamlRoot_Changed;
            FitToWindow();
        };
        Unloaded += (_, _) =>
        {
            if (_root is not null)
                _root.Changed -= XamlRoot_Changed;
            _root = null;
        };
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => FitToWindow();

    // A long license would otherwise stretch the dialog to the window's edges in shorter windows.
    private void FitToWindow()
    {
        if (_root is not null)
            LicenseScroller.MaxHeight = Math.Max(MinTextHeight, _root.Size.Height - DialogChromeAndMargin);
    }
}
