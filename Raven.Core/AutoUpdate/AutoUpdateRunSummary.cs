using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Raven.Core.Persistence;

namespace Raven.Core.AutoUpdate;

/// <summary>How a background update run ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutoUpdateOutcome>))]
public enum AutoUpdateOutcome
{
    Completed,
    SkippedMeteredConnection,
    SkippedBatterySaver,
    CheckFailed,
    Cancelled,

    /// <summary>A UI owner took the pass over; returned to the headless host, never recorded.</summary>
    HandedOver,
}

/// <summary>What one background update run did, as kept in <c>AutoUpdateHistory.json</c>.</summary>
/// <param name="Updated">Titles of apps updated, now or staged until they next start.</param>
/// <param name="Failed">Titles of apps whose update failed.</param>
/// <param name="UncheckedCount">Installed apps whose update check failed.</param>
/// <param name="Cancelled">Titles of apps the user cancelled from Downloads during the run.</param>
/// <param name="UpdatedProductIds">Store IDs of the apps in <paramref name="Updated"/>, in the same order.</param>
public sealed record AutoUpdateRunSummary(
    DateTimeOffset FinishedAt,
    AutoUpdateOutcome Outcome,
    IReadOnlyList<string> Updated,
    IReadOnlyList<string> Failed,
    int UncheckedCount = 0,
    IReadOnlyList<string>? Cancelled = null,
    IReadOnlyList<string>? UpdatedProductIds = null)
{
    // Missing or null collections in a saved row contain no recorded app names.
    public IReadOnlyList<string> Updated { get; init => field = value ?? []; } = Updated ?? [];
    public IReadOnlyList<string> Failed { get; init => field = value ?? []; } = Failed ?? [];
    public IReadOnlyList<string> Cancelled { get; init => field = value ?? []; } = Cancelled ?? [];
    public IReadOnlyList<string> UpdatedProductIds { get; init => field = value ?? []; } = UpdatedProductIds ?? [];

    public static JsonTypeInfo<List<AutoUpdateRunSummary>> JsonTypeInfo { get; } =
        CoreJsonContext.Default.ListAutoUpdateRunSummary;
}
