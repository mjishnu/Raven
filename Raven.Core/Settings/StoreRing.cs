namespace Raven.Core.Settings;

/// <summary>
/// The Windows Insider channel Raven asks the Store's update service for builds from. Saved by
/// name, so don't rename members.
/// </summary>
public enum StoreRing
{
    Retail,
    ReleasePreview,
    Slow,
    Fast,
}
