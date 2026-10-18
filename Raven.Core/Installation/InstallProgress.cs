namespace Raven.Core.Installation;

/// <summary>Progress of a custom (loose) install. C2 replaces it with percent-only progress.</summary>
public sealed record InstallProgress(int Percent, string? State, string? Activity);
