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
/// Persistent per-product download state that the download/install pipeline reads and writes:
/// where files went, their verified hashes, and the last error.
/// </summary>
public interface IDownloadRecordStore
{
    DownloadRecordSnapshot? GetRecord(string productId);

    string? GetDownloadedFileHash(string productId, string filePath);

    void SetDownloadPath(string productId, string downloadPath);

    void RemoveObsoleteFileEntries(string productId, HashSet<string> validPaths);

    /// <summary>Records a downloaded file, or updates the entry already recorded for it.</summary>
    /// <param name="hash">Only pass a hash once the file is confirmed complete on disk. A null hash
    /// keeps the hash already recorded for the file.</param>
    void AddDownloadedFile(string productId, string filePath, string? hash, bool isMainPackage);

    void ClearDownloadedFileHash(string productId, string filePath);

    void RemoveDownloadedFileEntry(string productId, string filePath);

    void SetLastError(string productId, Exception? error);

    /// <summary>Writes pending changes to disk now.</summary>
    void Flush();
}
