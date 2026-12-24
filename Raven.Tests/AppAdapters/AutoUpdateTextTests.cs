using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Services;

namespace Raven.Tests.AppAdapters;

public sealed class AutoUpdateTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly FormattingLocalizer Localizer = new();

    private static AutoUpdateRunSummary Run(
        AutoUpdateOutcome outcome = AutoUpdateOutcome.Completed,
        string[]? updated = null,
        string[]? failed = null,
        int uncheckedCount = 0,
        string[]? cancelled = null,
        string[]? updatedProductIds = null) =>
        new(Now, outcome, updated ?? [], failed ?? [], uncheckedCount, cancelled ?? [], updatedProductIds ?? []);

    [Fact]
    public void Notification_WhenNothingChanged_IsNull()
    {
        Assert.Null(AutoUpdateText.Notification(Run(), Localizer));
        Assert.Null(AutoUpdateText.Notification(Run(AutoUpdateOutcome.SkippedMeteredConnection), Localizer));
    }

    [Fact]
    public void Notification_UpdatedOnly()
    {
        var notification = AutoUpdateText.Notification(Run(updated: ["App A", "App B"]), Localizer);

        Assert.NotNull(notification);
        Assert.Equal("AutoUpdate_NotificationUpdatedTitle", notification.Title);
        Assert.Equal(["AutoUpdate_UpdatedApps(App A, App B)"], notification.Lines);
        Assert.Null(notification.ProductId);
    }

    [Fact]
    public void Notification_OneAppUpdated_OpensThatApp()
    {
        var notification = AutoUpdateText.Notification(Run(updated: ["App A"], updatedProductIds: ["PA"]), Localizer);

        Assert.NotNull(notification);
        Assert.Equal("PA", notification.ProductId);
    }

    [Fact]
    public void Notification_OneAppUpdatedAndOneFailed_OpensUpdates()
    {
        var notification = AutoUpdateText.Notification(
            Run(updated: ["App A"], failed: ["App B"], updatedProductIds: ["PA"]), Localizer);

        Assert.NotNull(notification);
        Assert.Null(notification.ProductId);
    }

    [Fact]
    public void Notification_WithFailures_UsesTheFailedTitleAndBothLines()
    {
        var notification = AutoUpdateText.Notification(Run(updated: ["App A"], failed: ["App B", "App C"]), Localizer);

        Assert.NotNull(notification);
        Assert.Equal("AutoUpdate_NotificationFailedTitle", notification.Title);
        Assert.Equal(["AutoUpdate_UpdatedApps(App A)", "AutoUpdate_FailedApps(App B, App C)"], notification.Lines);
    }

    [Fact]
    public void Notification_WithOnlyFailures_UsesTheFailedTitleAndOneLine()
    {
        var notification = AutoUpdateText.Notification(Run(failed: ["App B"]), Localizer);

        Assert.NotNull(notification);
        Assert.Equal("AutoUpdate_NotificationFailedTitle", notification.Title);
        Assert.Equal(["AutoUpdate_FailedApps(App B)"], notification.Lines);
    }

    [Fact]
    public void DetailLines_ListsThreeNamesThenTheRest()
    {
        var lines = AutoUpdateText.DetailLines(Run(updated: ["A", "B", "C", "D", "E"]), Localizer);

        Assert.Equal(["AutoUpdate_UpdatedApps(AutoUpdate_MoreNames(A, B, C|2))"], lines);
    }

    [Fact]
    public void DetailLines_ListsExactlyThreeNamesWithoutMore()
    {
        var lines = AutoUpdateText.DetailLines(Run(failed: ["A", "B", "C"]), Localizer);

        Assert.Equal(["AutoUpdate_FailedApps(A, B, C)"], lines);
    }

    [Fact]
    public void DetailLines_ListsAppsTheUserCancelledLast()
    {
        var lines = AutoUpdateText.DetailLines(Run(updated: ["A"], failed: ["B"], cancelled: ["C"]), Localizer);

        Assert.Equal(["AutoUpdate_UpdatedApps(A)", "AutoUpdate_FailedApps(B)", "AutoUpdate_CancelledApps(C)"], lines);
    }

    [Fact]
    public void Notification_WhenTheUserOnlyCancelled_IsNull()
    {
        Assert.Null(AutoUpdateText.Notification(Run(cancelled: ["A"]), Localizer));
    }

    [Fact]
    public void Result_CountsAppsTheUserCancelled()
    {
        var result = AutoUpdateText.Result(Run(updated: ["A"], cancelled: ["B", "C"]), Localizer);

        Assert.Equal("AutoUpdate_ResultUpdated(1|0) · AutoUpdate_ResultCancelledCount(2)", result);
    }

    [Theory]
    [InlineData(AutoUpdateOutcome.Completed, "AutoUpdate_ResultUpToDate")]
    [InlineData(AutoUpdateOutcome.SkippedMeteredConnection, "AutoUpdate_ResultSkippedMeteredConnection")]
    [InlineData(AutoUpdateOutcome.SkippedBatterySaver, "AutoUpdate_ResultSkippedBatterySaver")]
    [InlineData(AutoUpdateOutcome.CheckFailed, "AutoUpdate_ResultCheckFailed")]
    [InlineData(AutoUpdateOutcome.Cancelled, "AutoUpdate_ResultCancelled")]
    public void Result_DescribesEachOutcome(AutoUpdateOutcome outcome, string expected)
    {
        Assert.Equal(expected, AutoUpdateText.Result(Run(outcome), Localizer));
    }

    [Fact]
    public void Result_CountsUpdatesAndUncheckedApps()
    {
        var result = AutoUpdateText.Result(Run(updated: ["A"], failed: ["B"], uncheckedCount: 2), Localizer);

        Assert.Equal("AutoUpdate_ResultUpdated(1|1) · AutoUpdate_ResultNotChecked(2)", result);
    }

    [Fact]
    public void Result_AppendsUncheckedAppsToASkippedOutcome()
    {
        var result = AutoUpdateText.Result(Run(AutoUpdateOutcome.Cancelled, uncheckedCount: 1), Localizer);

        Assert.Equal("AutoUpdate_ResultCancelled · AutoUpdate_ResultNotChecked(1)", result);
    }

    [Fact]
    public void Result_LeavesOutUncheckedAppsWhenTheCheckFailed()
    {
        var result = AutoUpdateText.Result(Run(AutoUpdateOutcome.CheckFailed, uncheckedCount: 3), Localizer);

        Assert.Equal("AutoUpdate_ResultCheckFailed", result);
    }

    private sealed class FormattingLocalizer : ILocalizer
    {
        public string Get(string key) => key;
        public string Format(string key, params object[] args) => $"{key}({string.Join("|", args)})";
    }
}
