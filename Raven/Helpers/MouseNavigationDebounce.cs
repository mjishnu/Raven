namespace Raven.Helpers;

/// <summary>
/// Treats mouse back/forward presses that come too quickly after the last one as switch chatter, so
/// one physical press goes back one page. A deliberate double press is slower than <see cref="Window"/>.
/// </summary>
internal sealed class MouseNavigationDebounce
{
    private static readonly ulong Window = (ulong)TimeSpan.FromMilliseconds(150).TotalMicroseconds;

    private ulong? _last;

    /// <param name="timestamp">The press's <c>PointerPoint.Timestamp</c>, in microseconds.</param>
    /// <returns>False for a bounce of the last press, measured from that last bounce.</returns>
    public bool Accept(ulong timestamp)
    {
        var bounce = _last is { } last && timestamp >= last && timestamp - last < Window;
        _last = timestamp;
        return !bounce;
    }
}
