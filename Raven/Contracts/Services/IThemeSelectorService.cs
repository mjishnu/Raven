
namespace Raven.Contracts.Services;

public interface IThemeSelectorService
{
    AppTheme Theme
    {
        get;
    }

    Task InitializeAsync();

    Task SetThemeAsync(AppTheme theme);

    Task SetRequestedThemeAsync();
}
