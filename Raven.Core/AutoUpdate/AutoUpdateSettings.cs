using System.Text.Json.Serialization;

namespace Raven.Core.AutoUpdate;

/// <summary>How often the background update check runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutoUpdateInterval>))]
public enum AutoUpdateInterval
{
    // Retained only to read older preferences; the service migrates it to Daily.
    SixHours = 0,
    TwelveHours = 1,
    Daily = 2,
    Weekly = 3,
    Monthly = 4,
}

/// <summary>
/// The user's background update preferences, saved as one <c>RavenSettings.AutoUpdate</c> value. The
/// properties are settable, not <c>init</c>, because the source-generated JSON reader assigns every
/// init-only property and would turn a field missing from the file into <c>default</c>. Treat an
/// instance as immutable and change it with <c>with</c>.
/// </summary>
public sealed record AutoUpdateSettings
{
    public bool Enabled { get; set; }

    public AutoUpdateInterval Interval { get; set; } = AutoUpdateInterval.Daily;

    public bool SkipOnMeteredConnection { get; set; } = true;

    public bool SkipOnBatterySaver { get; set; } = true;

    /// <summary>Delete an app's downloaded files and its Downloads row once it is updated or already current.</summary>
    public bool DeleteAfterUpdate { get; set; } = true;

    /// <summary>Legacy opt-out list, used when no explicit selection has been saved.</summary>
    public IReadOnlyList<string> ExcludedPackageFamilies { get; set => field = value ?? []; } = [];

    /// <summary>When present, only these families are updated; unlisted and newly installed apps are excluded.</summary>
    public IReadOnlyList<string>? IncludedPackageFamilies { get; set; }

    public bool IsExcluded(string packageFamilyName) =>
        IncludedPackageFamilies is { } included
            ? !included.Contains(packageFamilyName, StringComparer.OrdinalIgnoreCase)
            : ExcludedPackageFamilies.Contains(packageFamilyName, StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns a copy with the family's inclusion changed in the active selection mode.</summary>
    public AutoUpdateSettings WithAppIncluded(string packageFamilyName, bool included)
    {
        if (IncludedPackageFamilies is { } selected)
        {
            return this with
            {
                IncludedPackageFamilies = UpdateFamilies(selected, packageFamilyName, included),
                ExcludedPackageFamilies = [],
            };
        }

        return this with
        {
            ExcludedPackageFamilies = UpdateFamilies(ExcludedPackageFamilies, packageFamilyName, !included),
        };
    }

    private static IReadOnlyList<string> UpdateFamilies(IReadOnlyList<string> families, string packageFamilyName, bool add) =>
        (string[])[.. (add
                ? families.Append(packageFamilyName)
                : families.Where(family => !string.Equals(family, packageFamilyName, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
}
