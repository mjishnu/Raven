using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Raven.Helpers;

namespace Raven;

// Code-only (no MainWindow.xaml): as a XAML root, WindowEx made the XAML compiler generate
// metadata for WinUIEx's obsolete Icon type, which surfaced as a CS0618 warning.
public sealed partial class MainWindow : WindowEx
{
    public MainWindow()
    {
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        // Device-independent pixels, so the limit follows display scaling (unlike the presenter's
        // PreferredMinimum*, which are raw pixels).
        MinWidth = 500;
        MinHeight = 500;
        PersistenceId = "MainWindow";
        SystemBackdrop = new MicaBackdrop();

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets/Raven.ico"));
        Content = null;
        Title = "AppDisplayName".GetLocalized();
    }
}
