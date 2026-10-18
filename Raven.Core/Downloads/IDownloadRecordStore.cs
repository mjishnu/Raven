using StoreListings.Library;

namespace Raven.Core.Downloads;

public sealed record DownloadedFileInfo(string Path, string? Hash, bool IsMainPackage);

public sealed record DownloadRecordSnapshot(
    string ProductId,
    string Title,
    InstallerType InstallerType,
    string? PackageFamilyName,
    IReadOnlyList<DownloadedFileInfo> Files
);

/// <summary>
/// What the download pipeline keeps per product: its downloaded files with their verified hashes, so
/// verified files are reused instead of downloaded again, and the folder they are in. The store's owner
/// observes these calls; errors are not stored here but returned on the job's result.
/// </summary>
public interface IDownloadRecordStore
{
    /// <summary>The product's record, created from these details when there is none.</summary>
    DownloadRecordSnapshot EnsureRecord(string productId, string title, InstallerType installerType, string? packageFamilyName);

    /// <summary>The hash recorded for a verified file, or null.</summary>
    string? GetFileHash(string productId, string filePath);

    /// <summary>A download into <paramref name="downloadPath"/> starts; entries for other files are dropped.</summary>
    void DownloadStarted(string productId, string downloadPath, IReadOnlySet<string> expectedPaths);

    /// <summary>The file is about to be overwritten: forget it and its hash.</summary>
    void ForgetFile(string productId, string filePath);

    /// <summary>The file is on disk and matches <paramref name="hash"/> (null when no digest was published).</summary>
    void FileVerified(string productId, string filePath, string? hash, bool isMainPackage);
}
