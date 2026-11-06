using Raven.Core.AutoUpdate;
using Raven.Core.Packages;
using Raven.ViewModels;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed partial class AppViewModelTests
{
    [Fact]
    public async Task AppPagesAndSettings_SynchronizeSelectedAppsAndTheMainSwitch()
    {
        _autoUpdateInstalled.Apps =
        [
            new("Contoso_family", "Contoso", new System.Version(1, 0), "x64"),
            new("Other_family", "Other", new System.Version(1, 0), "x64"),
        ];
        await _autoUpdate.LoadCommand.ExecuteAsync(null);
        var contoso = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        var other = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await contoso.LoadAsync(AutoUpdateProduct("Contoso_family"));
            await other.LoadAsync(AutoUpdateProduct("Other_family"));
            Assert.False(contoso.IsAutoUpdateEnabled);
            Assert.False(other.IsAutoUpdateEnabled);

            contoso.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;

            Assert.True(_autoUpdate.IsEnabled);
            Assert.True(contoso.IsAutoUpdateEnabled);
            Assert.False(other.IsAutoUpdateEnabled);
            Assert.Equal([true, false], _autoUpdate.Apps.Select(app => app.IsIncluded));
            Assert.True(_autoUpdateService.Current.IsExcluded("New_family"));

            _autoUpdate.Apps[1].IsIncluded = true;
            await _autoUpdate.PendingSave;
            Assert.True(other.IsAutoUpdateEnabled);
            _autoUpdate.Apps[0].IsIncluded = false;
            await _autoUpdate.PendingSave;
            Assert.False(contoso.IsAutoUpdateEnabled);
            Assert.True(other.IsAutoUpdateEnabled);

            _autoUpdate.Apps[0].IsIncluded = true;
            await _autoUpdate.PendingSave;
            Assert.True(contoso.IsAutoUpdateEnabled);
            Assert.True(other.IsAutoUpdateEnabled);
            _autoUpdate.IsEnabled = false;
            await _autoUpdate.PendingSave;
            Assert.False(contoso.IsAutoUpdateEnabled);
            Assert.False(other.IsAutoUpdateEnabled);

            contoso.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;
            await _autoUpdate.LoadCommand.ExecuteAsync(null);
            Assert.True(_autoUpdate.IsEnabled);
            Assert.True(contoso.IsAutoUpdateEnabled);
            Assert.False(other.IsAutoUpdateEnabled);
            Assert.Equal([true, false], _autoUpdate.Apps.Select(app => app.IsIncluded));
        }
        finally
        {
            contoso.Unload();
            other.Unload();
        }
    }

    [Fact]
    public async Task EnablingThisApp_FromDisabled_SelectsOnlyThisApp()
    {
        _autoUpdateSettings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings
        {
            ExcludedPackageFamilies = ["CONTOSO_FAMILY", "Other_family"],
        };
        await _autoUpdateService.InitializeAsync();
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            Assert.True(model.CanAutoUpdate);
            Assert.False(model.IsAutoUpdateEnabled);

            model.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;

            Assert.True(model.IsAutoUpdateEnabled);
            Assert.True(_autoUpdate.IsEnabled);
            Assert.True(_autoUpdateService.Current.Enabled);
            Assert.False(_autoUpdateService.Current.IsExcluded("Contoso_family"));
            Assert.True(_autoUpdateService.Current.IsExcluded("Other_family"));
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task DisablingThisApp_KeepsTheMainSwitchOnAndDoesNotAffectAnotherApp()
    {
        _autoUpdateSettings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
        await _autoUpdateService.InitializeAsync();
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            Assert.True(model.IsAutoUpdateEnabled);

            model.IsAutoUpdateEnabled = false;
            await _autoUpdate.PendingSave;

            Assert.True(_autoUpdateService.Current.Enabled);
            Assert.True(_autoUpdateService.Current.IsExcluded("Contoso_family"));
            await model.LoadAsync(AutoUpdateProduct("Other_family"));
            Assert.True(model.IsAutoUpdateEnabled);
            await model.LoadAsync(AutoUpdateProduct("CONTOSO_FAMILY"));
            Assert.False(model.IsAutoUpdateEnabled);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task EnablingThisApp_WhenRegistrationFails_RestoresItsCheckbox()
    {
        _autoUpdateTasks.ExitCodes["/Create"] = 1;
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            model.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;

            Assert.False(model.IsAutoUpdateEnabled);
            Assert.False(_autoUpdateService.Current.Enabled);
            Assert.True(_autoUpdate.HasError);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task SettingsChanges_UpdateTheCurrentAppsCheckbox()
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            Assert.False(model.IsAutoUpdateEnabled);

            _autoUpdate.IsEnabled = true;
            await _autoUpdate.PendingSave;
            Assert.True(model.IsAutoUpdateEnabled);

            await _autoUpdate.SetAppEnabledAsync("Contoso_family", false);
            Assert.False(model.IsAutoUpdateEnabled);

            await _autoUpdate.SetAppEnabledAsync("Contoso_family", true);
            Assert.True(model.IsAutoUpdateEnabled);
            _autoUpdate.IsEnabled = false;
            await _autoUpdate.PendingSave;
            Assert.False(model.IsAutoUpdateEnabled);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task UninstalledPackagedApp_CannotEnableAutomaticUpdates()
    {
        var model = CreateModel();
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));

            Assert.False(model.CanAutoUpdate);
            Assert.False(model.CheckForUpdatesCommand.CanExecute(null));
            model.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;

            Assert.False(model.IsAutoUpdateEnabled);
            Assert.False(_autoUpdateService.Current.Enabled);
            Assert.Empty(_autoUpdateTasks.Calls);
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task AutoUpdateVisibility_RefreshesAfterRemovalAndReinstallation()
    {
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var model = CreateModel(installed);
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            Assert.True(model.CanAutoUpdate);
            Assert.True(model.CanCheckForUpdates);
            model.SelectActionCommand.Execute(AppAction.Install);
            Assert.True(model.CanAutoUpdate);
            model.SelectActionCommand.Execute(AppAction.Open);

            installed.Version = null;
            await model.PrimaryActionCommand.ExecuteAsync(null);
            Assert.False(model.CanAutoUpdate);
            Assert.False(model.CanCheckForUpdates);
            Assert.False(model.CheckForUpdatesCommand.CanExecute(null));
            Assert.False(model.IsAutoUpdateEnabled);

            installed.Version = "1.0.0.0";
            await model.PrimaryActionCommand.ExecuteAsync(null);
            Assert.True(model.CanAutoUpdate);
            Assert.True(model.CanCheckForUpdates);
            Assert.True(model.CheckForUpdatesCommand.CanExecute(null));
            model.Unload();
            Assert.False(model.CanCheckForUpdates);
            Assert.False(model.CheckForUpdatesCommand.CanExecute(null));
        }
        finally { model.Unload(); }
    }

    [Fact]
    public async Task SwitchingProducts_ResetsAutoUpdateVisibilityAndIgnoresAnOlderLookup()
    {
        var installed = new EmptyInstalledPackages { Version = "1.0.0.0" };
        var model = CreateModel(installed);
        var olderLookup = new TaskCompletionSource<InstalledPackage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task olderLoad = Task.CompletedTask;
        try
        {
            await model.LoadAsync(AutoUpdateProduct("Contoso_family"));
            Assert.True(model.CanAutoUpdate);
            installed.OnFind = _ => olderLookup.Task;

            olderLoad = model.LoadAsync(AutoUpdateProduct("Uninstalled_family"));
            Assert.False(model.CanAutoUpdate);
            Assert.False(model.CanCheckForUpdates);

            installed.OnFind = null;
            await model.LoadAsync(AutoUpdateProduct("Installed_family"));
            Assert.True(model.CanAutoUpdate);
            olderLookup.TrySetResult(null);
            await olderLoad;

            Assert.Equal("Installed_family", model.Product!.PackageFamilyName);
            Assert.True(model.CanAutoUpdate);
            Assert.True(model.CanCheckForUpdates);
        }
        finally
        {
            olderLookup.TrySetResult(null);
            await olderLoad;
            model.Unload();
        }
    }

    [Fact]
    public async Task ActiveUpdate_LoadStillAllowsAutomaticUpdatesForAnInstalledApp()
    {
        var product = AutoUpdateProduct("Contoso_family");
        using var job = new CancellationTokenSource();
        var item = _downloads.TryBeginJob(
            new(Jobs.Harness.ProductId, InstallerType.Packaged, Market.US, Lang.en), job, product: product);
        Assert.NotNull(item);
        _dispatcher.Drain();
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(product);

            Assert.True(model.IsBusy);
            Assert.Same(item, model.ActiveDownload);
            Assert.True(model.CanAutoUpdate);
            Assert.True(model.CanCheckForUpdates);
        }
        finally
        {
            model.Unload();
            _downloads.EndJob(Jobs.Harness.ProductId, job);
        }
    }

    [Theory]
    [InlineData(InstallerType.Unpackaged, "Contoso_family")]
    [InlineData(InstallerType.Packaged, null)]
    [InlineData(InstallerType.Packaged, " ")]
    public async Task UnsupportedProducts_CannotEnableAutomaticUpdates(InstallerType installerType, string? family)
    {
        var model = CreateModel(new EmptyInstalledPackages { Version = "1.0.0.0" });
        try
        {
            await model.LoadAsync(AutoUpdateProduct(family, installerType));
            Assert.False(model.CanAutoUpdate);
            model.IsAutoUpdateEnabled = true;
            await _autoUpdate.PendingSave;

            Assert.False(model.IsAutoUpdateEnabled);
            Assert.False(_autoUpdateService.Current.Enabled);
            Assert.Empty(_autoUpdateTasks.Calls);
        }
        finally { model.Unload(); }
    }

    private static ProductData AutoUpdateProduct(string? family, InstallerType installerType = InstallerType.Packaged) => new()
    {
        ProductId = Jobs.Harness.ProductId, Title = "Contoso", Description = "Details", PublisherName = "Contoso",
        Logo = new Image(string.Empty, "Transparent", 0, 0), Screenshots = [], Rating = 0, RatingCount = 0,
        InstallerType = installerType, PackageFamilyName = family,
    };
}
