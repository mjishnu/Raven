namespace Raven.Core.Updates;

/// <summary>An installed Store app for which the Store has a verified newer version.</summary>
/// <param name="InstalledArchRid">The installed package's architecture (null when neutral); the update
/// is downloaded for it.</param>
/// <param name="IsRegistrationPending">A newer version is already staged and registers when the app next
/// starts. The Updates page still lists it (E5 decides how to show it).</param>
public sealed record AvailableUpdate(
    string PackageFamilyName,
    string ProductId,
    string Title,
    string? LogoUrl,
    string PublisherName,
    string InstalledVersion,
    string StoreVersion,
    string? RevisionId,
    bool IsBundle,
    string? InstalledArchRid = null,
    bool IsRegistrationPending = false
);
