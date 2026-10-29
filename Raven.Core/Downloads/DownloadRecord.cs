using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Raven.Core.Installation;
using Raven.Core.Persistence;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>The Downloads.json contract. Preserve property names and numeric status values.</summary>
public sealed record DownloadRecord
{
    public DateTime LastAccessedAt { get; init; } = DateTime.UtcNow;
    public string ProductId { get; init; } = string.Empty;
    public string? RevisionId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? LogoUrl { get; init; }
    public string PublisherName { get; init; } = string.Empty;
    public DownloadStatus Status { get; init; } = DownloadStatus.Pending;
    public List<DownloadedFile> DownloadedFiles { get; init; } = [];
    public InstallerType InstallerType { get; init; }
    public bool WasDownloadOnly { get; init; }
    public PackageVersionTarget? VersionTarget { get; init; }
    public bool IgnoreDependencyFilter { get; init; }
    public bool InstallDependenciesSeparately { get; init; }
    public string? PackageFamilyName { get; init; }
    public string? DownloadPath { get; init; }
    public InstallFailureInfo? PersistedError { get; init; }

    public static JsonTypeInfo<List<DownloadRecord>> JsonTypeInfo { get; } =
        new CoreJsonContext(new JsonSerializerOptions { WriteIndented = true }).ListDownloadRecord;
}
