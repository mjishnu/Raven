using Raven.Contracts.Services;
using Raven.Services;
using Windows.ApplicationModel.Core;

namespace Raven.Tests.AppAdapters;

public class PreferenceBoundaryTests
{
    [Theory]
    [InlineData("999999", AppTheme.Default)]
    [InlineData("-1", AppTheme.Default)]
    [InlineData("Light", AppTheme.Light)]
    [InlineData("Dark", AppTheme.Dark)]
    public void SavedTheme_RequiresADefinedValue(string saved, AppTheme expected) =>
        Assert.Equal(expected, ThemeSelectorService.ParseTheme(saved));

    [Theory]
    [InlineData(AppRestartFailureReason.RestartPending)]
    [InlineData(AppRestartFailureReason.NotInForeground)]
    [InlineData(AppRestartFailureReason.InvalidUser)]
    [InlineData(AppRestartFailureReason.Other)]
    public void NativeRestartReturningAReason_ReportsFailure(AppRestartFailureReason reason) =>
        Assert.Throws<InvalidOperationException>(() => AppLifetime.RequestRestart(() => reason));
}
