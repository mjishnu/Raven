using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;

namespace Raven.Services;

/// <param name="ProductId">The app a click opens; null opens Updates.</param>
public sealed record AutoUpdateNotification(string Title, IReadOnlyList<string> Lines, string? ProductId = null);

/// <summary>The words for a background update run: its toast, and its line in Settings.</summary>
public static class AutoUpdateText
{
    private const int NamesShown = 3;

    /// <summary>Null when the run neither updated nor failed an app; the user knows what they cancelled.</summary>
    public static AutoUpdateNotification? Notification(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        if (run.Updated.Count == 0 && run.Failed.Count == 0)
            return null;

        if (run.Failed.Count > 0)
            return new AutoUpdateNotification(localizer.Get("AutoUpdate_NotificationFailedTitle"), DetailLines(run, localizer));

        var productId = run.UpdatedProductIds is [var only] ? only : null;
        return new AutoUpdateNotification(localizer.Get("AutoUpdate_NotificationUpdatedTitle"), DetailLines(run, localizer), productId);
    }

    /// <summary>One line describing the outcome, for Settings.</summary>
    public static string Result(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        var text = run.Outcome switch
        {
            AutoUpdateOutcome.Completed when run.Updated.Count == 0 && run.Failed.Count == 0 && run.Cancelled.Count == 0 => localizer.Get("AutoUpdate_ResultUpToDate"),
            AutoUpdateOutcome.Completed => localizer.Format("AutoUpdate_ResultUpdated", run.Updated.Count, run.Failed.Count),
            AutoUpdateOutcome.SkippedMeteredConnection => localizer.Get("AutoUpdate_ResultSkippedMeteredConnection"),
            AutoUpdateOutcome.SkippedBatterySaver => localizer.Get("AutoUpdate_ResultSkippedBatterySaver"),
            AutoUpdateOutcome.CheckFailed => localizer.Get("AutoUpdate_ResultCheckFailed"),
            AutoUpdateOutcome.Cancelled => localizer.Get("AutoUpdate_ResultCancelled"),
            _ => throw new ArgumentOutOfRangeException(nameof(run), run.Outcome, "Unknown outcome."),
        };

        if (run.Cancelled.Count > 0)
            text = $"{text} · {localizer.Format("AutoUpdate_ResultCancelledCount", run.Cancelled.Count)}";
        return run.UncheckedCount > 0 && run.Outcome != AutoUpdateOutcome.CheckFailed
            ? $"{text} · {localizer.Format("AutoUpdate_ResultNotChecked", run.UncheckedCount)}"
            : text;
    }

    /// <summary>"Updated: …", "Couldn't update: …" and "Cancelled: …" when any; three names, then "and N more".</summary>
    public static IReadOnlyList<string> DetailLines(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        var lines = new List<string>(3);
        if (run.Updated.Count > 0)
            lines.Add(localizer.Format("AutoUpdate_UpdatedApps", Names(run.Updated, localizer)));
        if (run.Failed.Count > 0)
            lines.Add(localizer.Format("AutoUpdate_FailedApps", Names(run.Failed, localizer)));
        if (run.Cancelled.Count > 0)
            lines.Add(localizer.Format("AutoUpdate_CancelledApps", Names(run.Cancelled, localizer)));
        return lines;
    }

    private static string Names(IReadOnlyList<string> titles, ILocalizer localizer)
    {
        var shown = string.Join(", ", titles.Take(NamesShown));
        return titles.Count > NamesShown
            ? localizer.Format("AutoUpdate_MoreNames", shown, titles.Count - NamesShown)
            : shown;
    }
}
