using System.Text.Json;
using Raven.Core.Persistence;

namespace Raven.Core.Settings;

/// <summary>
/// The user's settings file (<c>LocalSettings.json</c>): one JSON-encoded value per key. Keys this
/// version doesn't know are kept as they are. A value that can't be read as its setting's type, or a
/// file another process keeps locked, yields the setting's default instead of an error (the next read
/// tries the file again; a write still fails).
/// </summary>
public sealed class SettingsStore : PersistentJsonStoreBase<Dictionary<string, string>>, ISettingsStore
{
    /// <param name="readOnly">Never move or write the file (another process owns it).</param>
    public SettingsStore(string filePath, bool readOnly = false)
        : base(filePath, readOnly)
    {
    }

    public async Task<T> GetAsync<T>(Setting<T> setting)
    {
        Dictionary<string, string> values;
        try
        {
            values = await LoadCacheAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return setting.Default;
        }

        if (!values.TryGetValue(setting.Key, out var json) || json is null)
            return setting.Default;

        try
        {
            return JsonSerializer.Deserialize(json, setting.TypeInfo) is T value ? value : setting.Default;
        }
        catch (JsonException)
        {
            return setting.Default;
        }
    }

    public Task SetAsync<T>(Setting<T> setting, T value)
    {
        var json = JsonSerializer.Serialize(value, setting.TypeInfo);
        return UpdateCacheAsync(values =>
        {
            values[setting.Key] = json;
            if (setting.Key == RavenSettings.Proxy.Key)
            {
                // The atomic proxy record supersedes these fields, which may contain old URL passwords.
                values.Remove(RavenSettings.ProxyMode.Key);
                values.Remove(RavenSettings.ProxyUrl.Key);
                values.Remove(RavenSettings.ProxyUsername.Key);
            }
        });
    }

    protected override Dictionary<string, string> CreateEmptyCache() => [];

    protected override Dictionary<string, string> CloneCache(Dictionary<string, string> cache) => new(cache);

    protected override Dictionary<string, string>? DeserializeCache(string json) =>
        JsonSerializer.Deserialize(json, CoreJsonContext.Default.DictionaryStringString);

    protected override string SerializeCache(Dictionary<string, string> cache) =>
        JsonSerializer.Serialize(cache, CoreJsonContext.Default.DictionaryStringString);
}
