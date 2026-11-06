using Raven.Core.Platform;
using StoreListings.Library;

namespace Raven.Core.Settings;

public class ArchitectureSelectorService : IArchitectureSelectorService
{
    private readonly ISettingsStore _settings;
    private readonly object _changeLock = new();
    private Task _pendingChange = Task.CompletedTask;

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

    public Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture) =>
        QueueChange(SystemInfo.ToArchRid(architecture), false);

    public Task ResetToDefaultAsync() => QueueChange(SystemInfo.GetSystemArchRid(), true);

    private Task QueueChange(string archRid, bool force)
    {
        lock (_changeLock)
            return _pendingChange = ChangeAsync(_pendingChange, archRid, force);
    }

    private async Task ChangeAsync(Task previous, string archRid, bool force)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { /* The previous caller observes its error; later choices may retry. */ }
        if (!force && string.Equals(SelectedArchRid, archRid, StringComparison.OrdinalIgnoreCase))
            return;
        await _settings.SetAsync(RavenSettings.PreferredArchitecture, archRid).ConfigureAwait(false);
        SelectedArchRid = archRid;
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
