using System.Text.Json.Serialization.Metadata;

namespace Raven.Core.Settings;

/// <summary>
/// One saved setting: its key in <c>LocalSettings.json</c>, the value used when it is missing or
/// unreadable, and the source-generated JSON metadata for its type (reflection-based JSON is
/// unavailable under NativeAOT). Every setting Raven saves is declared in <see cref="RavenSettings"/>.
/// </summary>
/// <param name="TypeInfo">Metadata for <typeparamref name="T"/>, e.g. from <c>CoreJsonContext</c>.</param>
/// <param name="Normalize">Applied to every value read, e.g. to give a set of package family names a
/// case-insensitive comparer.</param>
public sealed record Setting<T>(string Key, T Default, JsonTypeInfo TypeInfo, Func<T, T>? Normalize = null);

/// <summary>Whether this process may change the settings file.</summary>
public enum SettingsAccess
{
    ReadWrite,

    /// <summary>For a process that only reads the settings another process owns.</summary>
    ReadOnly,
}

/// <summary>Reads and writes the user's settings.</summary>
public interface ISettingsStore
{
    /// <summary>The saved value, or the setting's default when it is missing or unreadable.</summary>
    Task<T> GetAsync<T>(Setting<T> setting);

    /// <exception cref="InvalidOperationException">The store is read-only.</exception>
    Task SetAsync<T>(Setting<T> setting, T value);
}
