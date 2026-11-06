using Microsoft.Extensions.Logging;
using Raven.Core.Settings;

namespace Raven.Core.AutoUpdate;

/// <summary>Owns background update preferences and reconciles the per-user task with saved preferences.</summary>
public sealed partial class AutoUpdateService(ISettingsStore settings, AutoUpdateScheduler scheduler, ILogger<AutoUpdateService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _legacyIntervalMigrationPending;

    /// <summary>Treat as immutable: change it only through <see cref="UpdateAsync"/>.</summary>
    public AutoUpdateSettings Current { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var saved = await settings.GetAsync(RavenSettings.AutoUpdate).ConfigureAwait(false);
        _legacyIntervalMigrationPending = saved.Interval == AutoUpdateInterval.SixHours;
        Current = NormalizeInterval(saved);
    }

    /// <summary>Applies the change to the latest value; a failed save restores the previous schedule where possible.</summary>
    public Task UpdateAsync(Func<AutoUpdateSettings, AutoUpdateSettings> change) => UpdateAsync(change, false);

    private async Task UpdateAsync(Func<AutoUpdateSettings, AutoUpdateSettings> change, bool reset)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = Current;
            var after = NormalizeInterval(change(before));
            var reschedule = after.Enabled && (!before.Enabled || after.Interval != before.Interval || _legacyIntervalMigrationPending);
            var removeDisabled = !after.Enabled && (before.Enabled || reset);
            var previousExecutable = reschedule || removeDisabled
                ? await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable).ConfigureAwait(false) : null;
            if (reschedule)
                await scheduler.RegisterAsync(after.Interval).ConfigureAwait(false);

            try
            {
                await settings.SetAsync(RavenSettings.AutoUpdate, after).ConfigureAwait(false);
            }
            catch
            {
                if (reschedule)
                    await RestoreScheduleAsync(before).ConfigureAwait(false);
                throw;
            }

            Current = after;
            _legacyIntervalMigrationPending = false;
            if (removeDisabled)
                await RemoveDisabledTaskAsync(CancellationToken.None).ConfigureAwait(false);
            if (reschedule || removeDisabled)
            {
                try
                {
                    await scheduler.RemoveLegacyTaskAsync(previousExecutable).ConfigureAwait(false);
                    if (after.Enabled)
                        await RememberExecutableAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (error is AutoUpdateScheduleException or IOException or UnauthorizedAccessException)
                {
                    // Keep the previous executable identity until legacy cleanup succeeds,
                    // including when this install moved and the old task still targets it.
                    LogMigrationFailed(error);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SetExcludedAsync(string packageFamilyName, bool excluded) =>
        UpdateAsync(preferences => preferences.WithAppIncluded(packageFamilyName, !excluded));

    public Task ResetToDefaultAsync() => UpdateAsync(_ => new AutoUpdateSettings(), true);

    /// <summary>Repairs the actual XML definition and removes owned tasks left by older versions or failed saves.</summary>
    public async Task EnsureScheduledAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousExecutable = await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable).ConfigureAwait(false);
            if (!Current.Enabled)
            {
                await RemoveDisabledTaskAsync(cancellationToken).ConfigureAwait(false);
                await scheduler.RemoveLegacyTaskAsync(previousExecutable, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_legacyIntervalMigrationPending || !await scheduler.IsScheduleCurrentAsync(Current.Interval, cancellationToken).ConfigureAwait(false))
            {
                await scheduler.RegisterAsync(Current.Interval, cancellationToken).ConfigureAwait(false);
            }

            if (_legacyIntervalMigrationPending)
            {
                await settings.SetAsync(RavenSettings.AutoUpdate, Current).ConfigureAwait(false);
                _legacyIntervalMigrationPending = false;
            }

            // Retire the old name only after the replacement has been established.
            await scheduler.RemoveLegacyTaskAsync(previousExecutable, cancellationToken).ConfigureAwait(false);
            await RememberExecutableAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task RememberExecutableAsync() =>
        settings.SetAsync(RavenSettings.AutoUpdateTaskExecutable, scheduler.ExecutablePath);

    private async Task RestoreScheduleAsync(AutoUpdateSettings before)
    {
        try
        {
            if (before.Enabled)
                await scheduler.RegisterAsync(before.Interval).ConfigureAwait(false);
            else
                await scheduler.UnregisterAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Preserve the original preferences write error even if schtasks cannot start.
            // Preferences remain authoritative. EnsureScheduled queries XML on the next launch,
            // so recovery does not depend on an in-memory flag or a successful marker write.
            LogRestoreFailed(error);
        }
    }

    private async Task RemoveDisabledTaskAsync(CancellationToken cancellationToken)
    {
        try
        {
            var previousExecutable = await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable).ConfigureAwait(false);
            await scheduler.RemoveOwnedTaskAsync(previousExecutable, cancellationToken).ConfigureAwait(false);
        }
        catch (AutoUpdateScheduleException error)
        {
            // The background process reads disabled preferences and exits without installing.
            LogUnregisterFailed(error);
        }
    }

    private static AutoUpdateSettings NormalizeInterval(AutoUpdateSettings preferences) =>
        preferences.Interval == AutoUpdateInterval.SixHours
            ? preferences with { Interval = AutoUpdateInterval.Daily }
            : preferences;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Couldn't remove the background update task")]
    private partial void LogUnregisterFailed(Exception error);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Couldn't restore the previous background update schedule; saved preferences will be reconciled on the next launch")]
    private partial void LogRestoreFailed(Exception error);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Couldn't finish migrating the background update task; registration metadata is retained for retry")]
    private partial void LogMigrationFailed(Exception error);
}
