using Microsoft.Extensions.Logging;
using Raven.Core.Settings;

namespace Raven.Core.AutoUpdate;

/// <summary>
/// Owns the background update preferences and keeps the per-user scheduled task in step with them.
/// Only the UI process changes either; the headless run just reads the saved preferences. Changes
/// run one at a time, so two quick changes can't overwrite each other.
/// </summary>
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
        // Keep the legacy interval on disk until a successful save/registration, so a failed
        // migration is retried on the next launch without requiring another persisted flag.
    }

    /// <summary>Applies <paramref name="change"/> to the latest value; changes run one at a time.</summary>
    /// <exception cref="AutoUpdateScheduleException">Registering the task failed; nothing was saved.</exception>
    public async Task UpdateAsync(Func<AutoUpdateSettings, AutoUpdateSettings> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = Current;
            var after = NormalizeInterval(change(before));

            // Register first, so a failure leaves the saved preferences as they were.
            if (after.Enabled && (!before.Enabled || after.Interval != before.Interval || _legacyIntervalMigrationPending))
                await RegisterAsync(after.Interval, CancellationToken.None).ConfigureAwait(false);

            await settings.SetAsync(RavenSettings.AutoUpdate, after).ConfigureAwait(false);
            Current = after;
            _legacyIntervalMigrationPending = false;

            // A task that outlives the preference only runs and exits, so a failed delete isn't fatal.
            if (before.Enabled && !after.Enabled)
            {
                try
                {
                    await scheduler.UnregisterAsync().ConfigureAwait(false);
                }
                catch (AutoUpdateScheduleException error)
                {
                    LogUnregisterFailed(error);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Changes the family's inclusion in the active selection mode, ignoring case, without duplicates.</summary>
    public Task SetExcludedAsync(string packageFamilyName, bool excluded) =>
        UpdateAsync(settings => settings.WithAppIncluded(packageFamilyName, !excluded));

    public Task ResetToDefaultAsync() => UpdateAsync(_ => new AutoUpdateSettings());

    /// <summary>Refreshes a missing task, another Raven.exe's registration, or a retired interval.</summary>
    /// <exception cref="AutoUpdateScheduleException">Re-registering failed.</exception>
    public async Task EnsureScheduledAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Current.Enabled)
                return;

            if (_legacyIntervalMigrationPending)
            {
                await RegisterAsync(Current.Interval, cancellationToken).ConfigureAwait(false);
                await settings.SetAsync(RavenSettings.AutoUpdate, Current).ConfigureAwait(false);
                _legacyIntervalMigrationPending = false;
                return;
            }

            var registeredFor = await settings.GetAsync(RavenSettings.AutoUpdateTaskExecutable).ConfigureAwait(false);
            if (string.Equals(registeredFor, scheduler.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                && await scheduler.IsRegisteredAsync(cancellationToken).ConfigureAwait(false))
                return;

            await RegisterAsync(Current.Interval, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AutoUpdateSettings NormalizeInterval(AutoUpdateSettings preferences) =>
        preferences.Interval == AutoUpdateInterval.SixHours
            ? preferences with { Interval = AutoUpdateInterval.Daily }
            : preferences;

    private async Task RegisterAsync(AutoUpdateInterval interval, CancellationToken cancellationToken)
    {
        await scheduler.RegisterAsync(interval, cancellationToken).ConfigureAwait(false);
        await settings.SetAsync(RavenSettings.AutoUpdateTaskExecutable, scheduler.ExecutablePath).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Couldn't remove the background update task")]
    private partial void LogUnregisterFailed(Exception error);
}
