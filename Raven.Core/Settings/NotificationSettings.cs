namespace Raven.Core.Settings;

/// <summary>
/// Which Windows notifications the user wants. The properties are settable, not <c>init</c>, because the
/// source-generated JSON reader would turn an init-only property missing from the file into <c>false</c>.
/// Treat an instance as immutable and change it with <c>with</c>.
/// </summary>
public sealed record NotificationSettings
{
    /// <summary>An install started from an app's page finished.</summary>
    public bool AppInstalls { get; set; } = true;

    /// <summary>A background update run updated an app or failed to.</summary>
    public bool AutomaticUpdates { get; set; } = true;
}
