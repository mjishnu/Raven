using System.Text.Json;
using Raven.Core.Persistence;
using Raven.Core.Platform;
using Raven.Core.Updates;

namespace Raven.Core.AutoUpdate;

/// <summary>
/// What a headless pass leaves for the UI owner that took over from it: the apps still to update,
/// and what the pass already did, so the resumed pass records one merged history entry.
/// </summary>
/// <param name="Remaining">Apps whose job never ran or was cancelled by the handover.</param>
/// <param name="Updated">Titles of apps the headless pass updated.</param>
/// <param name="Failed">Titles of apps whose update failed in the headless pass.</param>
/// <param name="Cancelled">Titles of apps the user cancelled in the headless pass; not to be tried again.</param>
/// <param name="UncheckedCount">Installed apps whose update check failed.</param>
/// <param name="UpdatedProductIds">Store IDs of the apps in <paramref name="Updated"/>, in the same order.</param>
public sealed record AutoUpdateHandover(
    DateTimeOffset CreatedAt,
    IReadOnlyList<AvailableUpdate> Remaining,
    IReadOnlyList<string> Updated,
    IReadOnlyList<string> Failed,
    IReadOnlyList<string> Cancelled,
    int UncheckedCount,
    IReadOnlyList<string> UpdatedProductIds);

/// <summary>Keeps one <see cref="AutoUpdateHandover"/> in <c>AutoUpdateHandover.json</c> between two processes.</summary>
public sealed class AutoUpdateHandoverStore(RavenPaths paths, TimeProvider time)
{
    /// <summary>An older handover belongs to a pass that has long ended; its list is stale.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    public async Task SaveAsync(AutoUpdateHandover handover)
    {
        Directory.CreateDirectory(paths.ApplicationDataDirectory);
        var json = JsonSerializer.Serialize(handover, CoreJsonContext.Default.AutoUpdateHandover);
        // A process killed mid-write must not leave half a file for the UI owner.
        var temp = paths.AutoUpdateHandoverFile + ".tmp";
        await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
        File.Move(temp, paths.AutoUpdateHandoverFile, overwrite: true);
    }

    /// <summary>Reads and deletes the handover.</summary>
    /// <returns>Null when there is none, it can't be read, or it is older than an hour.</returns>
    public async Task<AutoUpdateHandover?> TakeAsync()
    {
        var file = paths.AutoUpdateHandoverFile;
        string json;
        try
        {
            json = await File.ReadAllTextAsync(file).ConfigureAwait(false);
            File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // FileNotFoundException and DirectoryNotFoundException are IOExceptions: no handover.
            return null;
        }

        AutoUpdateHandover? handover;
        try
        {
            handover = JsonSerializer.Deserialize(json, CoreJsonContext.Default.AutoUpdateHandover);
        }
        catch (JsonException)
        {
            return null;
        }

        return handover is { Remaining: not null, Updated: not null, Failed: not null, Cancelled: not null, UpdatedProductIds: not null }
            && !handover.Remaining.Any(update => update is null)
            && time.GetUtcNow() - handover.CreatedAt <= MaxAge
                ? handover
                : null;
    }
}
