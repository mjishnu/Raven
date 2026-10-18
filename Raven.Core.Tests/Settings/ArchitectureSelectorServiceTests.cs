using Raven.Core.Platform;
using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Tests.Settings;

public class ArchitectureSelectorServiceTests
{
    private sealed class MemorySettings : ILocalSettingsService
    {
        public Dictionary<string, object?> Values { get; } = [];

        public Task<T?> ReadSettingAsync<T>(string key) =>
            Task.FromResult(Values.TryGetValue(key, out var v) ? (T?)v : default);

        public Task SaveSettingAsync<T>(string key, T value)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task InitializeUsesSavedArchitecture()
    {
        var settings = new MemorySettings { Values = { ["PreferredArchitectureRid"] = " ARM64 " } };
        var service = new ArchitectureSelectorService(settings);

        await service.InitializeAsync();

        Assert.Equal("arm64", service.SelectedArchRid);
        Assert.Equal(StoreEdgeFDArch.ARM64, service.SelectedStoreEdgeArchitecture);
    }

    [Fact]
    public async Task InitializeFallsBackToSystemArchAndSavesIt()
    {
        var settings = new MemorySettings { Values = { ["PreferredArchitectureRid"] = "mips" } };
        var service = new ArchitectureSelectorService(settings);

        await service.InitializeAsync();

        Assert.Equal(SystemInfo.GetSystemArchRid(), service.SelectedArchRid);
        Assert.Equal(SystemInfo.GetSystemArchRid(), settings.Values["PreferredArchitectureRid"]);
    }

    [Fact]
    public async Task SetSelectedArchitecturePersistsTheRid()
    {
        var settings = new MemorySettings();
        var service = new ArchitectureSelectorService(settings);

        await service.SetSelectedArchitectureAsync(StoreEdgeFDArch.X86);

        Assert.Equal("x86", service.SelectedArchRid);
        Assert.Equal("x86", settings.Values["PreferredArchitectureRid"]);
    }
}
