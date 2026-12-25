namespace Raven.Core.Updates;

/// <summary>An installed Store app for which the Store has a verified newer version.</summary>
/// <param name="InstalledArchRid">The installed package's architecture (this PC's when neutral); the update
/// keeps it when the newest version has it.</param>
/// <param name="IsRegistrationPending">A newer version is already staged and registers when the app next
/// starts. The Updates page still lists it.</param>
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
