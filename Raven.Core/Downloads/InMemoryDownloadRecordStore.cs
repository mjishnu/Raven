using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>
/// A record store that lives only as long as its process, for hosts with no downloads list of their
/// own (the background update). Nothing is written to disk. Every method takes one lock, so the
/// pipeline's jobs can run side by side; calls for a product without a record are ignored.
/// </summary>
public sealed class InMemoryDownloadRecordStore : IDownloadRecordStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Record> _records = [];

    public DownloadRecordSnapshot EnsureRecord(string productId, string title, InstallerType installerType, string? packageFamilyName)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(productId, out var record))
            {
                record = new Record(title, installerType, packageFamilyName);
                _records.Add(productId, record);
            }

            return new DownloadRecordSnapshot(productId, record.Title, record.InstallerType, record.PackageFamilyName, (DownloadedFileInfo[])[.. record.Files]);
        }
    }

    public string? GetFileHash(string productId, string filePath)
    {
        lock (_lock)
            return _records.GetValueOrDefault(productId)?.Files.Find(f => PathEquals(f.Path, filePath))?.Hash;
    }

    public void DownloadStarted(string productId, string downloadPath, IReadOnlySet<string> expectedPaths)
    {
        lock (_lock)
            _records.GetValueOrDefault(productId)?.Files.RemoveAll(f => !expectedPaths.Contains(f.Path));
    }

    public void ForgetFile(string productId, string filePath)
    {
        lock (_lock)
            _records.GetValueOrDefault(productId)?.Files.RemoveAll(f => PathEquals(f.Path, filePath));
    }

    public void FileVerified(string productId, string filePath, string? hash, bool isMainPackage)
    {
        lock (_lock)
        {
            if (_records.GetValueOrDefault(productId) is not { } record)
                return;

            var file = new DownloadedFileInfo(filePath, hash, isMainPackage);
            var index = record.Files.FindIndex(f => PathEquals(f.Path, filePath));
            if (index < 0)
                record.Files.Add(file);
            else
                record.Files[index] = file;
        }
    }

    private static bool PathEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class Record(string title, InstallerType installerType, string? packageFamilyName)
    {
        public string Title { get; } = title;

        public InstallerType InstallerType { get; } = installerType;

        public string? PackageFamilyName { get; } = packageFamilyName;

        public List<DownloadedFileInfo> Files { get; } = [];
    }
}
