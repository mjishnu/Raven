namespace Raven.Core.Downloads;

/// <summary>A specific build of a product. <see cref="Id"/> identifies it in a fresh Store query.</summary>
/// <param name="Architecture">x64, x86, arm64 or neutral.</param>
public sealed record PackageVersionTarget(string Id, string Version, string Architecture, string FileName)
{
    /// <summary>The architecture to query the Store with: the build's own, or the user's preference for neutral.</summary>
    public string? ArchRid => Architecture == "neutral" ? null : Architecture;
}
