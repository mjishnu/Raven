using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public class AppearanceSettingsViewModelTests
{
    private sealed class Themes(AppTheme initial = AppTheme.Default) : IThemeSelectorService
    {
        public AppTheme Theme { get; private set; } = initial;
        public Exception? SaveFailure { get; set; }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetRequestedThemeAsync() => Task.CompletedTask;
        public Task SetThemeAsync(AppTheme theme)
        {
            if (SaveFailure is not null)
                return Task.FromException(SaveFailure);
            Theme = theme;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("Light", AppTheme.Light)]
    [InlineData("Dark", AppTheme.Dark)]
    [InlineData("Default", AppTheme.Default)]
    public async Task XamlStringParameter_SelectsTheme(string parameter, AppTheme expected)
    {
        var themes = new Themes();
        var model = new AppearanceSettingsViewModel(themes, NullLogger<AppearanceSettingsViewModel>.Instance);
        await model.SwitchThemeCommand.ExecuteAsync(parameter);
        Assert.Equal(expected, themes.Theme);
        Assert.Equal(expected, model.Theme);
    }

    [Theory]
    [InlineData(AppTheme.Default, "Light")]
    [InlineData(AppTheme.Light, "Dark")]
    [InlineData(AppTheme.Dark, "Default")]
    public async Task FailedSave_RefreshesCheckedBindingsForUnchangedTheme(AppTheme initial, string requested)
    {
        var themes = new Themes(initial) { SaveFailure = new IOException("Settings file is locked") };
        var model = new AppearanceSettingsViewModel(themes, NullLogger<AppearanceSettingsViewModel>.Instance);
        var changed = new List<string?>();
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        await model.SwitchThemeCommand.ExecuteAsync(requested);

        Assert.Equal(initial, themes.Theme);
        Assert.Equal(initial, model.Theme);
        Assert.Contains(nameof(model.IsLight), changed);
        Assert.Contains(nameof(model.IsDark), changed);
        Assert.Contains(nameof(model.IsDefault), changed);
    }

    [Fact]
    public async Task FailedSave_ShowsLocalizedErrorThatClearsAfterSuccessfulRetry()
    {
        var themes = new Themes(AppTheme.Light) { SaveFailure = new IOException("Settings file is locked") };
        var model = new AppearanceSettingsViewModel(themes, NullLogger<AppearanceSettingsViewModel>.Instance);

        await model.SwitchThemeCommand.ExecuteAsync("Dark");

        Assert.True(model.HasError);
        Assert.Equal("Settings_PreferenceSaveFailed", model.ErrorMessage);
        themes.SaveFailure = null;

        await model.SwitchThemeCommand.ExecuteAsync("Dark");

        Assert.Equal(AppTheme.Dark, model.Theme);
        Assert.False(model.HasError);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task Refresh_ClearsSaveErrorAndRefreshesCheckedBindingsForUnchangedTheme()
    {
        var themes = new Themes(AppTheme.Light) { SaveFailure = new IOException("Settings file is locked") };
        var model = new AppearanceSettingsViewModel(themes, NullLogger<AppearanceSettingsViewModel>.Instance);
        await model.SwitchThemeCommand.ExecuteAsync("Dark");
        Assert.True(model.HasError);
        var changed = new List<string?>();
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        model.Refresh();

        Assert.Equal(AppTheme.Light, model.Theme);
        Assert.False(model.HasError);
        Assert.Empty(model.ErrorMessage);
        Assert.Contains(nameof(model.IsLight), changed);
        Assert.Contains(nameof(model.IsDark), changed);
        Assert.Contains(nameof(model.IsDefault), changed);
    }
}
