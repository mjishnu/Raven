using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class ShellViewModelTests
{
    private sealed class TestNavigation(Func<CancellationToken, Task> open) : INavigationService
    {
        public event EventHandler<NavigationChangedEventArgs>? Navigated;
        public List<string> Pages { get; } = [];
        public object? LastParameter { get; private set; }
        public bool CanGoBack => Pages.Count > 1;
        public bool GoBack() => false;
        public bool GoForward() => false;

        public bool NavigateTo(string pageKey, object? parameter = null)
        {
            Pages.Add(pageKey);
            LastParameter = parameter;
            Navigated?.Invoke(this, new NavigationChangedEventArgs(pageKey));
            return true;
        }

        public async Task OpenProductAsync(string productId, InstallerType installerType, CancellationToken cancellationToken)
        {
            await open(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            NavigateTo(PageKeys.App);
        }
    }

    private sealed class TestNavigationView : INavigationViewService
    {
        public object? SettingsItem => null;
        public object? GetSelectedItem(string pageKey) => null;
    }

    private static ShellViewModel Create(TestNavigation navigation) =>
        new(navigation, new TestNavigationView(), NullLogger<ShellViewModel>.Instance, new TestLocale(), new StoreSearchService());

    [Fact]
    public async Task OpeningASuggestedApp_GoesStraightToItsPage()
    {
        var pending = new TaskCompletionSource();
        var navigation = new TestNavigation(_ => pending.Task);
        var model = Create(navigation);
        navigation.NavigateTo(PageKeys.Downloads);

        var opening = model.OpenProductAsync("9NTEST", InstallerType.Packaged);
        Assert.True(model.IsOpeningProduct);
        pending.SetResult();
        await opening;

        Assert.Equal([PageKeys.Downloads, PageKeys.App], navigation.Pages);
        Assert.False(model.IsOpeningProduct);
    }

    [Fact]
    public async Task NavigatingElsewhere_CancelsThePendingApp()
    {
        var navigation = new TestNavigation(ct => Task.Delay(Timeout.Infinite, ct));
        var model = Create(navigation);

        var opening = model.OpenProductAsync("9NTEST", InstallerType.Packaged);
        navigation.NavigateTo(PageKeys.Settings);
        await opening;

        Assert.Equal([PageKeys.Settings], navigation.Pages);
        Assert.False(model.IsOpeningProduct);
    }

    [Fact]
    public async Task FailedOpen_ShowsTheAppPagesErrorScreen()
    {
        var error = new InvalidOperationException("Not found");
        var navigation = new TestNavigation(_ => Task.FromException(error));
        var model = Create(navigation);

        await model.OpenProductAsync("9NTEST", InstallerType.Packaged);

        Assert.Equal([PageKeys.App], navigation.Pages);
        Assert.Equal(new FailedProduct("9NTEST", InstallerType.Packaged, error), navigation.LastParameter);
        Assert.False(model.IsOpeningProduct);
    }
}
