using Raven.Core.Platform;
using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Tests.Settings;

public class ArchitectureSelectorServiceTests
{
    [Fact]
    public async Task InitializeUsesSavedArchitecture()
    {
        var settings = new MemorySettingsStore { Values = { ["PreferredArchitectureRid"] = " ARM64 " } };
        var service = new ArchitectureSelectorService(settings);

        await service.InitializeAsync();

        Assert.Equal("arm64", service.SelectedArchRid);
        Assert.Equal(StoreEdgeFDArch.ARM64, service.SelectedStoreEdgeArchitecture);
    }

    [Theory]
    [InlineData("mips")]
    [InlineData(null)]
    public async Task InitializeFallsBackToSystemArch_WithoutWritingSettings(string? saved)
    {
        var settings = new MemorySettingsStore();
        if (saved is not null)
            settings.Values["PreferredArchitectureRid"] = saved;
        var service = new ArchitectureSelectorService(settings);

        await service.InitializeAsync();

        Assert.Equal(SystemInfo.GetSystemArchRid(), service.SelectedArchRid);
        Assert.Equal(saved, settings.Values.GetValueOrDefault("PreferredArchitectureRid"));
    }

    [Fact]
    public async Task SetSelectedArchitecturePersistsTheRid()
    {
        var settings = new MemorySettingsStore();
        var service = new ArchitectureSelectorService(settings);

        await service.SetSelectedArchitectureAsync(StoreEdgeFDArch.X86);

        Assert.Equal("x86", service.SelectedArchRid);
        Assert.Equal("x86", settings.Values["PreferredArchitectureRid"]);
    }
}
