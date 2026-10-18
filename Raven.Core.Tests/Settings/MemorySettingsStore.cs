namespace Raven.Core.Tests.Settings;

/// <summary>Settings held in memory, by key. Tests seed <see cref="Values"/> directly.</summary>
internal sealed class MemorySettingsStore : ISettingsStore
{
    public Dictionary<string, object?> Values { get; } = [];

    public Task<T> GetAsync<T>(Setting<T> setting) =>
        Task.FromResult(Values.TryGetValue(setting.Key, out var value) && value is T typed ? typed : setting.Default);

    public Task SetAsync<T>(Setting<T> setting, T value)
    {
        Values[setting.Key] = value;
        return Task.CompletedTask;
    }
}
