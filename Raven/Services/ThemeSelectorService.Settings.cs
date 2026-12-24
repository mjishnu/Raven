using Raven.Contracts.Services;

namespace Raven.Services;

public sealed partial class ThemeSelectorService
{
    internal static AppTheme ParseTheme(string? name) =>
        Enum.TryParse<AppTheme>(name, out var theme) && Enum.IsDefined(theme) ? theme : AppTheme.Default;
}
