using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.ViewModels;

public sealed partial class AppearanceSettingsViewModel : ObservableObject
{
    private readonly IThemeSelectorService _themes;
    private readonly ILogger<AppearanceSettingsViewModel> _logger;

    public AppearanceSettingsViewModel(IThemeSelectorService themes, ILogger<AppearanceSettingsViewModel> logger)
    {
        _themes = themes;
        _logger = logger;
        Theme = themes.Theme;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLight), nameof(IsDark), nameof(IsDefault))]
    public partial AppTheme Theme { get; private set; }

    public bool IsLight => Theme == AppTheme.Light;
    public bool IsDark => Theme == AppTheme.Dark;
    public bool IsDefault => Theme == AppTheme.Default;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage))]
    public partial bool HasError { get; private set; }

    public string ErrorMessage => HasError ? "Settings_PreferenceSaveFailed".GetLocalized() : string.Empty;

    public void Refresh()
    {
        HasError = false;
        if (Theme != _themes.Theme)
        {
            Theme = _themes.Theme;
        }
        else
        {
            // A clicked radio button needs correction even when the saved theme is unchanged.
            OnPropertyChanged(nameof(IsLight));
            OnPropertyChanged(nameof(IsDark));
            OnPropertyChanged(nameof(IsDefault));
        }
    }

    [RelayCommand]
    private async Task SwitchThemeAsync(string? value)
    {
        if (!Enum.TryParse<AppTheme>(value, out var theme))
            return;
        try
        {
            await _themes.SetThemeAsync(theme);
            Refresh();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save theme");
            Refresh();
            HasError = true;
        }
    }
}
