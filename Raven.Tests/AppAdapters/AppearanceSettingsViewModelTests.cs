using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public class AppearanceSettingsViewModelTests
{
    private sealed class Themes : IThemeSelectorService
    {
        public AppTheme Theme { get; private set; }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetRequestedThemeAsync() => Task.CompletedTask;
        public Task SetThemeAsync(AppTheme theme) { Theme = theme; return Task.CompletedTask; }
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
}
