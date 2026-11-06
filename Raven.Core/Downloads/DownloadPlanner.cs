using Microsoft.Extensions.Options;
using StoreListings.Library;

namespace Raven.Core.Downloads;

internal enum PlannedAction
{
    /// <summary>The record matches the published digest; verify current bytes before reusing them.</summary>
    Reuse,

    /// <summary>Fetch the file, using a block map when an attempt can reuse local data.</summary>
    Full,

}

/// <param name="ExpectedHash">The published digest the file must match: FE3's SHA-1 or an installer's SHA-256.</param>
/// <param name="StoredHash">The recorded hash of a <see cref="PlannedAction.Reuse"/> file.</param>
/// <param name="BlockmapCacheDirectory">Where the block-map CAB and XML for a fetched file are kept.</param>
internal sealed record PlannedFile(
    FileEntry Entry,
    string TargetPath,
    bool IsMain,
    string? ExpectedHash,
    PlannedAction Action,
    string? StoredHash,
    string BlockmapCacheDirectory
);

internal sealed record DownloadPlan(string DownloadDirectory, string DependenciesDirectory, IReadOnlyList<PlannedFile> Files)
{
    public string MainPackagePath => Files.Single(f => f.IsMain).TargetPath;

    public IEnumerable<string> DependencyPaths => Files.Where(f => !f.IsMain).Select(f => f.TargetPath);
}

/// <summary>
/// Decides what a download involves: which files (dependencies first, de-duplicated by URL), where
/// each goes, and whether it is reused or fetched.
/// </summary>
internal sealed class DownloadPlanner
{
    // Block-map CAB and XML caches live next to the files they describe, so removing an app's
    // download removes them too.
    private const string BlockmapCacheFolderName = ".blockmaps";

    private readonly IDownloadRecordStore _records;
    private readonly string _downloadsRoot;

    public DownloadPlanner(IDownloadRecordStore records, IOptions<PackageDownloaderOptions> options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Value.DownloadsRoot, nameof(options));
        _records = records;
        _downloadsRoot = options.Value.DownloadsRoot;
    }

    /// <summary>Plans the download and tells the record store which files it expects, so records of other files are dropped.</summary>
    public DownloadPlan Plan(FileEntry entry, DownloadRecordSnapshot record)
    {
        var appFolderName = SanitizeFolderName(record.Title);
        appFolderName = string.IsNullOrWhiteSpace(appFolderName)
            ? record.ProductId
            : $"{appFolderName} ({record.ProductId})";

        var appDirectory = Path.Combine(_downloadsRoot, appFolderName);
        var packageDirectory = Path.Combine(appDirectory, Path.GetFileNameWithoutExtension(NormalizeFileName(entry.FileName)));
        var dependenciesDirectory = Path.Combine(packageDirectory, "Dependencies");

        var flattened = new List<FileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(FileEntry node)
        {
            foreach (var dependency in node.Dependencies)
                Visit(dependency);

            if (seen.Add(node.Url))
                flattened.Add(node);
        }

        Visit(entry);

        bool IsMain(FileEntry file) => file.Url.Equals(entry.Url, StringComparison.OrdinalIgnoreCase);
        string TargetPath(FileEntry file) =>
            Path.Combine(IsMain(file) ? packageDirectory : dependenciesDirectory, NormalizeFileName(file.FileName));

        _records.DownloadStarted(
            record.ProductId,
            appDirectory,
            flattened.Select(TargetPath).ToHashSet(StringComparer.OrdinalIgnoreCase));

        var isUnpackaged = record.InstallerType == InstallerType.Unpackaged;
        var files = flattened.Select(file =>
        {
            var targetPath = TargetPath(file);
            var expectedHash = isUnpackaged ? file.Sha256 : file.Digest;

            // A matching record makes this a reuse candidate; the downloader checks current bytes.
            string? storedHash = null;
            var reuse = false;
            if (File.Exists(targetPath) && !string.IsNullOrWhiteSpace(expectedHash))
            {
                storedHash = _records.GetFileHash(record.ProductId, targetPath);
                reuse = !string.IsNullOrWhiteSpace(storedHash)
                    && string.Equals(storedHash.Trim(), expectedHash.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            return new PlannedFile(
                file,
                targetPath,
                IsMain(file),
                expectedHash,
                reuse ? PlannedAction.Reuse : PlannedAction.Full,
                storedHash,
                Path.Combine(packageDirectory, BlockmapCacheFolderName, Path.GetFileName(targetPath)));
        }).ToList();

        return new DownloadPlan(packageDirectory, dependenciesDirectory, files);
    }

    private static string NormalizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var leaf = Path.GetFileName(name);
        var cleaned = new string(leaf.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "installer" : cleaned;
    }

    private static string SanitizeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();

        // Avoid super-long paths.
        return cleaned.Length <= 80 ? cleaned : cleaned[..80];
    }
}
