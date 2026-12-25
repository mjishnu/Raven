using Raven.Contracts.Services;

namespace Raven.Models;

/// <summary>What the error panel shows when Store content fails to load.</summary>
public sealed record LoadError(string Title, string Subtitle, bool IsOffline, bool CanRetry = true)
{
    public string Glyph => IsOffline ? "\uF384" : "\uEBA0";

    /// <summary>The offline message for a network failure, otherwise the given text.</summary>
    public static LoadError From(Exception? error, ILocalizer localizer, string title, string subtitle = "") =>
        error is not null && NetworkErrors.IsNetworkError(error)
            ? new(localizer.Get("Network_Offline/Title"), localizer.Get("Network_Offline/Subtitle"), true)
            : new(title, subtitle, false);
}
