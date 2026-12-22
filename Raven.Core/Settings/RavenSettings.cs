using Raven.Core.AutoUpdate;
using Raven.Core.Persistence;

namespace Raven.Core.Settings;

/// <summary>
/// Every setting Raven saves. The keys and value formats are those earlier versions wrote, so
/// existing settings files keep working; don't rename them.
/// </summary>
public static class RavenSettings
{
    /// <summary>An <c>ElementTheme</c> name: <c>Default</c>, <c>Light</c> or <c>Dark</c>.</summary>
    public static Setting<string?> Theme { get; } = new("AppBackgroundRequestedTheme", null, CoreJsonContext.Default.String);

    /// <summary>A <c>Market</c> name, e.g. <c>US</c>.</summary>
    public static Setting<string?> Market { get; } = new("AppMarket", null, CoreJsonContext.Default.String);

    /// <summary>A <c>Lang</c> name, e.g. <c>en</c>.</summary>
    public static Setting<string?> Language { get; } = new("AppLanguage", null, CoreJsonContext.Default.String);

    /// <summary>A <see cref="Settings.StoreRing"/> name, e.g. <c>Retail</c>.</summary>
    public static Setting<string?> StoreRing { get; } = new("StoreRing", null, CoreJsonContext.Default.String);

    /// <summary><c>x64</c>, <c>x86</c> or <c>arm64</c>.</summary>
    public static Setting<string?> PreferredArchitecture { get; } = new("PreferredArchitectureRid", null, CoreJsonContext.Default.String);

    /// <summary>Atomic proxy configuration; legacy fields below are read until this is first saved.</summary>
    internal static Setting<SavedProxySettings?> Proxy { get; } = new("Proxy", null, CoreJsonContext.Default.SavedProxySettings);

    /// <summary>A legacy <c>ProxyMode</c> name: <c>System</c>, <c>None</c> or <c>Custom</c>.</summary>
    public static Setting<string?> ProxyMode { get; } = new("ProxyMode", null, CoreJsonContext.Default.String);

    /// <summary>The custom proxy, e.g. <c>http://127.0.0.1:8080</c>; kept while another mode is chosen.</summary>
    public static Setting<string?> ProxyUrl { get; } = new("ProxyUrl", null, CoreJsonContext.Default.String);

    /// <summary>The custom proxy's user name; its password is in the Windows Credential Locker.</summary>
    public static Setting<string?> ProxyUsername { get; } = new("ProxyUsername", null, CoreJsonContext.Default.String);

    public static Setting<bool> CheckForAppUpdatesOnStartup { get; } = new("CheckForAppUpdatesOnStartup", true, CoreJsonContext.Default.Boolean);

    /// <summary>When Raven last checked GitHub for a newer Raven, successfully.</summary>
    public static Setting<DateTimeOffset?> LastAppUpdateCheck { get; } = new("LastAppUpdateCheckUtc", null, CoreJsonContext.Default.NullableDateTimeOffset);

    public static Setting<NotificationSettings> Notifications { get; } = new("Notifications", new NotificationSettings(), CoreJsonContext.Default.NotificationSettings);

    /// <summary>The background update preferences; off until the user turns them on.</summary>
    public static Setting<AutoUpdateSettings> AutoUpdate { get; } = new("AutoUpdate", new AutoUpdateSettings(), CoreJsonContext.Default.AutoUpdateSettings);

    /// <summary>The Raven.exe the scheduled task was last registered for.</summary>
    public static Setting<string?> AutoUpdateTaskExecutable { get; } = new("AutoUpdateTaskExecutable", null, CoreJsonContext.Default.String);
}
