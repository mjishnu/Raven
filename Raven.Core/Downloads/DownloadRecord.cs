using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Raven.Core.Installation;
using Raven.Core.Persistence;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>The Downloads.json contract. Preserve property names and numeric status values.</summary>
public sealed record DownloadRecord
{
    // Setters let source-generated deserialization retain initializers for omitted fields.
    public DateTime LastAccessedAt { get; set; } = DateTime.UtcNow;
    public string ProductId { get; set; } = string.Empty;
    public string? RevisionId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
    public string PublisherName { get; set; } = string.Empty;
    public DownloadStatus Status { get; set; } = DownloadStatus.Pending;
    public List<DownloadedFile> DownloadedFiles { get; set; } = [];
    public InstallerType InstallerType { get; set; }
    public bool WasDownloadOnly { get; set; }
    public bool IsFromUpdateFlow { get; set; }
    public PackageVersionTarget? VersionTarget { get; set; }
    public bool IgnoreDependencyFilter { get; set; }
    public bool InstallDependenciesSeparately { get; set; }
    public string? PackageFamilyName { get; set; }
    public string? DownloadPath { get; set; }
    public InstallFailureInfo? PersistedError { get; set; }

    public static JsonTypeInfo<List<DownloadRecord>> JsonTypeInfo { get; } =
        new CoreJsonContext(new JsonSerializerOptions { WriteIndented = true }).ListDownloadRecord;
}
