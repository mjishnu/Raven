namespace Raven.Core.Settings;

/// <summary>Owns the notification preferences.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore never allocates a wait handle, and the service lives as long as the process.")]
public sealed class NotificationSettingsService(ISettingsStore settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Treat as immutable: change it only through <see cref="UpdateAsync"/>.</summary>
    public NotificationSettings Current { get; private set; } = new();

    public async Task InitializeAsync() =>
        Current = await settings.GetAsync(RavenSettings.Notifications).ConfigureAwait(false);

    /// <summary>Applies the change to the latest value; a failed save leaves <see cref="Current"/> as it was.</summary>
    public async Task UpdateAsync(Func<NotificationSettings, NotificationSettings> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var after = change(Current);
            await settings.SetAsync(RavenSettings.Notifications, after).ConfigureAwait(false);
            Current = after;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task ResetToDefaultAsync() => UpdateAsync(_ => new NotificationSettings());
}
