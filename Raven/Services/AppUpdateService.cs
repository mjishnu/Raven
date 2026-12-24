using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;

namespace Raven.Services;

/// <summary>Best-effort startup check. The dialog uses the same updater with a prefetched release.</summary>
public sealed class AppUpdateService(IAppUpdater updater, ISettingsStore settings, TimeProvider time, ILogger<AppUpdateService> logger)
{
    public async Task<GitHubReleaseInfo?> GetStartupReleaseAsync()
    {
        try
        {
            if (!await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup))
                return null;
            var last = await settings.GetAsync(RavenSettings.LastAppUpdateCheck);
            if (last.HasValue && time.GetUtcNow() - last.Value is var elapsed
                && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromHours(24))
                return null;
        }
        catch (Exception error) { logger.LogWarning(error, "Failed to read startup update preferences"); }

        try
        {
            var release = await updater.GetLatestAsync(CancellationToken.None);
            try { await settings.SetAsync<DateTimeOffset?>(RavenSettings.LastAppUpdateCheck, time.GetUtcNow()); }
            catch (Exception error) { logger.LogWarning(error, "Failed to persist last update check timestamp"); }
            return release.IsUpToDate ? null : release;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Startup update check failed");
            return null;
        }
    }
}
