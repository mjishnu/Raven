namespace Raven.Services;

/// <param name="ProductId">The app a click opens; null opens Updates.</param>
public sealed record ToastContent(string Title, IReadOnlyList<string> Lines, string? ProductId = null);
