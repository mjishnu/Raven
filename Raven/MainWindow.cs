using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Raven.Helpers;
using System.Runtime.InteropServices;

namespace Raven;

// Code-only (no MainWindow.xaml): as a XAML root, WindowEx made the XAML compiler generate
// metadata for WinUIEx's obsolete Icon type, which surfaced as a CS0618 warning.
public sealed partial class MainWindow : WindowEx
{
    [LibraryImport("user32.dll")]
    private static partial int EnableWindow(nint window, int enable);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    private readonly nint _handle;

    /// <summary>Whether the window is shown (minimized counts as shown); safe to read on any thread.</summary>
    internal bool IsShown => IsWindowVisible(_handle);

    // Disable the HWND so PopupRoot-hosted dialogs cannot accept edits during the final save.
    internal void SetInputEnabled(bool enabled) =>
        _ = EnableWindow(_handle, enabled ? 1 : 0);

    public MainWindow()
    {
        _handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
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
