using Raven.Core.Platform;
using StoreListings.Library;

namespace Raven.Core.Settings;

public class ArchitectureSelectorService : IArchitectureSelectorService
{
    private readonly ISettingsStore _settings;

    public string SelectedArchRid { get; private set; } = SystemInfo.GetSystemArchRid();

    public StoreEdgeFDArch SelectedStoreEdgeArchitecture => SystemInfo.ToStoreEdgeFDArch(SelectedArchRid);

    public ArchitectureSelectorService(ISettingsStore settings)
    {
        _settings = settings;
    }

    public async Task InitializeAsync()
    {
        var savedArchRid = await _settings.GetAsync(RavenSettings.PreferredArchitecture).ConfigureAwait(false);

        // A missing or unknown value means "this device's architecture"; it is saved only when the
        // user picks one.
        SelectedArchRid = TryNormalizeArchRid(savedArchRid, out var normalizedSavedArch)
            ? normalizedSavedArch
            : SystemInfo.GetSystemArchRid();
    }

    public async Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture)
    {
        var archRid = SystemInfo.ToArchRid(architecture);
        if (string.Equals(SelectedArchRid, archRid, StringComparison.OrdinalIgnoreCase))
            return;

        SelectedArchRid = archRid;
        await _settings.SetAsync(RavenSettings.PreferredArchitecture, SelectedArchRid).ConfigureAwait(false);
    }

    public async Task ResetToDefaultAsync()
    {
        SelectedArchRid = SystemInfo.GetSystemArchRid();
        await _settings.SetAsync(RavenSettings.PreferredArchitecture, SelectedArchRid).ConfigureAwait(false);
    }

    private static bool TryNormalizeArchRid(string? archRid, out string normalized)
    {
        normalized = archRid?.Trim().ToLowerInvariant() ?? string.Empty;

        if (normalized is "x64" or "x86" or "arm64")
            return true;

        normalized = string.Empty;
        return false;
    }
}
