using System.Reflection;
using Raven.Helpers;

namespace Raven.ViewModels;

public sealed class SettingsViewModel(
    AppearanceSettingsViewModel appearance,
    StoreSettingsViewModel store,
    ArchitectureSettingsViewModel architecture,
    AppUpdateSettingsViewModel appUpdates,
    StorageSettingsViewModel storage)
{
    public AppearanceSettingsViewModel Appearance { get; } = appearance;
    public StoreSettingsViewModel Store { get; } = store;
    public ArchitectureSettingsViewModel Architecture { get; } = architecture;
    public AppUpdateSettingsViewModel AppUpdates { get; } = appUpdates;
    public StorageSettingsViewModel Storage { get; } = storage;
    public string VersionDescription { get; } = GetVersionDescription();

    private static string GetVersionDescription()
    {
        var informationalVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;

        // Strip the leading 'v' prefix if present (e.g. "v1.0.0.1-beta" → "1.0.0.1-beta")
        // Also strip build metadata appended by the .NET SDK (e.g. "+ebd1faf..." → drop it)
        var versionText = informationalVersion.StartsWith('v')
            ? informationalVersion[1..]
            : informationalVersion;

        var plusIndex = versionText.IndexOf('+');
        if (plusIndex > 0)
            versionText = versionText[..plusIndex];

        return $"{"AppDisplayName".GetLocalized()} - {versionText}";
    }
}
