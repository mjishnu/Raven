using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;

namespace Raven.Services;

public sealed record AutoUpdateNotification(string Title, IReadOnlyList<string> Lines);

/// <summary>The words for a background update run: its toast, and its line in Settings.</summary>
public static class AutoUpdateText
{
    private const int NamesShown = 3;

    /// <summary>Null when the run neither updated nor failed an app.</summary>
    public static AutoUpdateNotification? Notification(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        if (run.Updated.Count == 0 && run.Failed.Count == 0)
            return null;

        var title = run.Failed.Count > 0 ? "AutoUpdate_NotificationFailedTitle" : "AutoUpdate_NotificationUpdatedTitle";
        return new AutoUpdateNotification(localizer.Get(title), DetailLines(run, localizer));
    }

    /// <summary>One line describing the outcome, for Settings.</summary>
    public static string Result(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        var text = run.Outcome switch
        {
            AutoUpdateOutcome.Completed when run.Updated.Count == 0 && run.Failed.Count == 0 => localizer.Get("AutoUpdate_ResultUpToDate"),
            AutoUpdateOutcome.Completed => localizer.Format("AutoUpdate_ResultUpdated", run.Updated.Count, run.Failed.Count),
            AutoUpdateOutcome.SkippedMeteredConnection => localizer.Get("AutoUpdate_ResultSkippedMeteredConnection"),
            AutoUpdateOutcome.SkippedBatterySaver => localizer.Get("AutoUpdate_ResultSkippedBatterySaver"),
            AutoUpdateOutcome.SkippedBusy => localizer.Get("AutoUpdate_ResultSkippedBusy"),
            AutoUpdateOutcome.CheckFailed => localizer.Get("AutoUpdate_ResultCheckFailed"),
            AutoUpdateOutcome.Cancelled => localizer.Get("AutoUpdate_ResultCancelled"),
            _ => throw new ArgumentOutOfRangeException(nameof(run), run.Outcome, "Unknown outcome."),
        };

        return run.UncheckedCount > 0 && run.Outcome != AutoUpdateOutcome.CheckFailed
            ? $"{text} · {localizer.Format("AutoUpdate_ResultNotChecked", run.UncheckedCount)}"
            : text;
    }

    /// <summary>"Updated: …" and/or "Couldn't update: …"; three names, then "and N more".</summary>
    public static IReadOnlyList<string> DetailLines(AutoUpdateRunSummary run, ILocalizer localizer)
    {
        var lines = new List<string>(2);
        if (run.Updated.Count > 0)
            lines.Add(localizer.Format("AutoUpdate_UpdatedApps", Names(run.Updated, localizer)));
        if (run.Failed.Count > 0)
            lines.Add(localizer.Format("AutoUpdate_FailedApps", Names(run.Failed, localizer)));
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
