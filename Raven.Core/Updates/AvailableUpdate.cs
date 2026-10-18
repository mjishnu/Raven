namespace Raven.Core.Updates;

/// <summary>An installed Store app for which the Store has a verified newer version.</summary>
public sealed record AvailableUpdate(
    string PackageFamilyName,
    string ProductId,
    string Title,
    string? LogoUrl,
    string PublisherName,
    string InstalledVersion,
    string StoreVersion,
    string? RevisionId,
    bool IsBundle
);
