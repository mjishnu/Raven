using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Raven.Contracts.Services;

namespace Raven.Services;

public sealed partial class ThemeSelectorService(ISettingsStore settings, IWindowProvider window) : IThemeSelectorService
{
    public AppTheme Theme { get; private set; } = AppTheme.Default;

    public async Task InitializeAsync()
    {
        var name = await settings.GetAsync(RavenSettings.Theme);
        Theme = ParseTheme(name);
    }

    public async Task SetThemeAsync(AppTheme theme)
    {
        Theme = theme;
        await SetRequestedThemeAsync();
        await settings.SetAsync(RavenSettings.Theme, theme.ToString());
    }

    public Task SetRequestedThemeAsync()
    {
        if (window.Window.Content is FrameworkElement root)
            root.RequestedTheme = (ElementTheme)Theme;
        window.Window.AppWindow.TitleBar.PreferredTheme = Theme switch
        {
            AppTheme.Light => TitleBarTheme.Light,
            AppTheme.Dark => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode,
        };
        return Task.CompletedTask;
    }
}
