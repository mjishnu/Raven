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

    /// <summary><c>x64</c>, <c>x86</c> or <c>arm64</c>.</summary>
    public static Setting<string?> PreferredArchitecture { get; } = new("PreferredArchitectureRid", null, CoreJsonContext.Default.String);

    public static Setting<bool> CheckForAppUpdatesOnStartup { get; } = new("CheckForAppUpdatesOnStartup", true, CoreJsonContext.Default.Boolean);

    /// <summary>When Raven last checked GitHub for a newer Raven, successfully.</summary>
    public static Setting<DateTimeOffset?> LastAppUpdateCheck { get; } = new("LastAppUpdateCheckUtc", null, CoreJsonContext.Default.NullableDateTimeOffset);
}
