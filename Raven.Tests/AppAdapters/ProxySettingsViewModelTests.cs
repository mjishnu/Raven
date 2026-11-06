using Microsoft.Extensions.Logging.Abstractions;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public class ProxySettingsViewModelTests
{
    private sealed class Proxy : IProxyService
    {
        public ProxyConfig Current { get; set; } = new(ProxyMode.System);
        public List<ProxyConfig> Saved { get; } = [];
        public Task InitializeAsync() => Task.CompletedTask;
        public Task ResetToDefaultAsync() => Task.CompletedTask;

        public Task SetAsync(ProxyConfig config)
        {
            Saved.Add(config);
            Current = ProxyService.Normalize(config);
            return Task.CompletedTask;
        }
    }

    private readonly Proxy _proxy = new();

    private ProxySettingsViewModel Create() => new(_proxy, TestLocalizer.Instance, NullLogger<ProxySettingsViewModel>.Instance);

    [Fact]
    public void ShowsTheSavedUrlAsTypeHostAndPort()
    {
        _proxy.Current = new(ProxyMode.Custom, "socks5://10.0.0.5:1080", "alice", "pw");

        var model = Create();

        Assert.Equal("SOCKS5", model.TypeNames[model.SelectedTypeIndex]);
        Assert.Equal("10.0.0.5", model.Host);
        Assert.Equal(1080, model.Port);
        Assert.Equal("alice", model.Username);
        Assert.False(model.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Save_BuildsTheUrlFromTheFields()
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.SelectedTypeIndex = model.TypeNames.IndexOf("SOCKS4");
        model.Host = " proxy.example ";
        model.Port = 1080;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "socks4://proxy.example:1080"), _proxy.Current);
        Assert.False(model.HasError);
        Assert.False(model.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Save_UsesAPastedUrl_AndShowsItAsFields()
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Host = "socks5://alice:pw@10.0.0.5:1080";

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "socks5://10.0.0.5:1080", "alice", "pw"), _proxy.Current);
        Assert.Equal(("10.0.0.5", 1080d, "alice"), (model.Host, model.Port, model.Username));
    }

    [Theory]
    [InlineData("127.0.0.1:8080", "socks5://127.0.0.1:8080")]
    [InlineData("::1", "socks5://[::1]:1080")]
    public async Task Save_AcceptsAPastedHostAndPort_AndIPv6(string host, string url)
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.SelectedTypeIndex = model.TypeNames.IndexOf("SOCKS5");
        model.Host = host;
        model.Port = 1080;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(url, _proxy.Current.Url);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedIPv6Proxy_CanChangeItsPortAndCredentials(bool reload)
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.SelectedTypeIndex = model.TypeNames.IndexOf("SOCKS5");
        model.Host = "::1";
        model.Port = 1080;
        await model.SaveCommand.ExecuteAsync(null);

        if (reload)
            model = Create();
        model.Port = 1081;
        model.Username = "alice";
        model.Password = "new-password";
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(new ProxyConfig(ProxyMode.Custom, "socks5://[::1]:1081", "alice", "new-password"), _proxy.Current);
        Assert.False(model.HasError);
        Assert.False(model.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task BracketedIPv6Host_SavesWithOnePairOfBrackets()
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Host = "[::1]";
        model.Port = 8080;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("http://[::1]:8080", _proxy.Current.Url);
        Assert.False(model.HasError);
    }

    [Fact]
    public void OffersEveryProxyTypeDotNetSupports() =>
        Assert.Equal(["HTTP", "HTTPS", "SOCKS4", "SOCKS4a", "SOCKS5"], Create().TypeNames);

    [Fact]
    public async Task Save_WithoutAPort_UsesTheTypesDefault()
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.SelectedTypeIndex = model.TypeNames.IndexOf("SOCKS4a");
        model.Host = "10.0.0.5";

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("socks4a://10.0.0.5:1080", _proxy.Current.Url);
        Assert.Equal(1080, model.Port);
    }

    [Fact]
    public async Task Save_ReportsAMissingHost()
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Port = 8080;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Settings_ProxyInvalidUrl", model.ErrorMessage);
        Assert.Equal(ProxyMode.System, _proxy.Current.Mode);
    }

    private sealed class DelayedProxy : IProxyService
    {
        public ProxyConfig Current { get; private set; } = new(ProxyMode.System);
        public List<ProxyConfig> Saved { get; } = [];
        public TaskCompletionSource FirstSave { get; } = new();
        public Task InitializeAsync() => Task.CompletedTask;
        public Task ResetToDefaultAsync() => Task.CompletedTask;

        public async Task SetAsync(ProxyConfig config)
        {
            Saved.Add(config);
            if (Saved.Count == 1)
                await FirstSave.Task;
            Current = ProxyService.Normalize(config);
        }
    }

    private static Task DrainSavesAsync(ProxySettingsViewModel model) =>
        model.PendingSave.WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task QuickModeChanges_SaveInOrderAndKeepTheNewestSelectionWithoutResaving()
    {
        var proxy = new DelayedProxy();
        var model = new ProxySettingsViewModel(proxy, TestLocalizer.Instance, NullLogger<ProxySettingsViewModel>.Instance);

        model.SelectedModeIndex = (int)ProxyMode.None;
        model.SelectedModeIndex = (int)ProxyMode.System;
        Assert.Single(proxy.Saved);
        proxy.FirstSave.SetResult();
        await DrainSavesAsync(model);

        Assert.Equal([ProxyMode.None, ProxyMode.System], proxy.Saved.Select(config => config.Mode));
        Assert.Equal((int)ProxyMode.System, model.SelectedModeIndex);
        Assert.Equal(ProxyMode.System, proxy.Current.Mode);
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task FinishingAnOldModeSave_PreservesNewCustomEdits()
    {
        var proxy = new DelayedProxy();
        var model = new ProxySettingsViewModel(proxy, TestLocalizer.Instance, NullLogger<ProxySettingsViewModel>.Instance);
        model.SelectedModeIndex = (int)ProxyMode.None;
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Host = "new.proxy";
        model.Port = 8888;
        model.Username = "new-user";
        model.Password = "new-password";

        proxy.FirstSave.SetResult();
        await DrainSavesAsync(model);

        Assert.Equal((int)ProxyMode.Custom, model.SelectedModeIndex);
        Assert.Equal(("new.proxy", 8888d, "new-user", "new-password"),
            (model.Host, model.Port, model.Username, model.Password));
        Assert.True(model.SaveCommand.CanExecute(null));
        Assert.Single(proxy.Saved);
    }

    [Fact]
    public async Task FinishingAnOldCustomSave_PreservesEditsMadeWhileSaving()
    {
        var proxy = new DelayedProxy();
        var model = new ProxySettingsViewModel(proxy, TestLocalizer.Instance, NullLogger<ProxySettingsViewModel>.Instance);
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Host = "first.proxy";
        var save = model.SaveCommand.ExecuteAsync(null);
        model.Host = "new.proxy";
        model.Port = 8888;

        proxy.FirstSave.SetResult();
        await save;

        Assert.Equal("http://first.proxy", proxy.Current.Url);
        Assert.Equal(("new.proxy", 8888d), (model.Host, model.Port));
        Assert.True(model.SaveCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.None)]
    public async Task PickingAnInactiveMode_SanitizesCredentialsInAPastedDraft(ProxyMode mode)
    {
        var model = Create();
        model.SelectedModeIndex = (int)ProxyMode.Custom;
        model.Host = "http://alice:secret@proxy:8080";

        model.SelectedModeIndex = (int)mode;
        await DrainSavesAsync(model);

        Assert.Equal(new ProxyConfig(mode, "http://proxy:8080", "alice", "secret"), _proxy.Current);
        Assert.Equal(("proxy", 8080d, "alice", "secret"), (model.Host, model.Port, model.Username, model.Password));
        Assert.False(model.HasError);
    }

    [Fact]
    public void PickingSystemOrNone_AppliesAtOnce_ButCustomWaitsForSave()
    {
        var model = Create();

        model.SelectedModeIndex = (int)ProxyMode.Custom;
        Assert.Empty(_proxy.Saved);

        model.SelectedModeIndex = (int)ProxyMode.None;
        Assert.Equal(ProxyMode.None, Assert.Single(_proxy.Saved).Mode);
    }
}
