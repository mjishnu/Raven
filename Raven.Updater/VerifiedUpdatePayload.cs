using System.IO.Compression;
using System.Security.Cryptography;
using Raven.Core.Updates;

namespace Raven.Updater;

internal interface IUpdatePayload : IDisposable
{
    IReadOnlyList<string> Files { get; }
    Stream OpenRead(string relative);
}

internal sealed class ZipUpdatePayload : IUpdatePayload
{
    private readonly FileStream _stream;
    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _entries;

    private ZipUpdatePayload(FileStream stream, ZipArchive archive, Dictionary<string, ZipArchiveEntry> entries)
    {
        _stream = stream;
        _archive = archive;
        _entries = entries;
        Files = Array.AsReadOnly(entries.Keys.ToArray());
    }

    public IReadOnlyList<string> Files { get; }

    public static IUpdatePayload Open(string archivePath, string digest, SelfUpdateFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || digest.Length != 71 || !digest[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The update requires a SHA-256 archive digest.");

        var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        ZipArchive? archive = null;
        try
        {
            var expected = Convert.FromHexString(digest.AsSpan(7));
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), expected))
                throw new InvalidDataException("The update archive does not match its release digest.");
            stream.Position = 0;
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var indexed = IndexEntries(archive, Path.GetDirectoryName(Path.GetFullPath(archivePath))!, files);
            return new ZipUpdatePayload(stream, archive, indexed);
        }
        catch
        {
            archive?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    public Stream OpenRead(string relative) => _entries.TryGetValue(relative, out var entry)
        ? entry.Open()
        : throw new FileNotFoundException("The update does not contain the requested file.", relative);

    public void Dispose()
    {
        try { _archive.Dispose(); }
        finally { _stream.Dispose(); }
    }

    private static Dictionary<string, ZipArchiveEntry> IndexEntries(ZipArchive archive, string root, SelfUpdateFiles files)
    {
        var entries = new List<(string Path, bool Directory, ZipArchiveEntry Entry)>();
        var allPaths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            // Unix symlinks/special files and Windows reparse points are never update payloads.
            var unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || unixType is not (0 or 0x8000 or 0x4000))
                throw new InvalidDataException("Update archives must not contain links or special files.");

            var directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var relative = NormalizePath(entry.FullName, directory);
            files.ResolveFile(root, relative);
            if (!allPaths.TryAdd(relative, directory))
                throw new InvalidDataException("The update archive contains duplicate Windows file paths.");
            entries.Add((relative, directory, entry));
        }

        foreach (var entry in entries)
        {
            for (var parent = Path.GetDirectoryName(entry.Path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (allPaths.TryGetValue(parent, out var directory) && !directory)
                    throw new InvalidDataException("An update file conflicts with a directory path.");
        }

        // Match the old extraction layout: one enclosing top-level directory may hold the release.
        var topLevels = entries.Select(entry => entry.Path.Split(Path.DirectorySeparatorChar)[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var unwrap = topLevels.Length == 1 && entries.All(entry => entry.Directory || entry.Path.Contains(Path.DirectorySeparatorChar));
        var prefixLength = unwrap ? topLevels[0].Length + 1 : 0;
        var result = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(entry => !entry.Directory))
            result.Add(entry.Path[prefixLength..], entry.Entry);
        if (!result.ContainsKey("Raven.exe") || !result.ContainsKey("Raven.Updater.exe"))
            throw new InvalidDataException("The update must contain Raven and its updater.");
        return result;
    }

    private static string NormalizePath(string path, bool directory)
    {
        var relative = path.Replace('\\', '/');
        if (directory) relative = relative[..^1];
        var parts = relative.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')
            || part.Any(character => character < ' ' || "<>:\"|?*".Contains(character)) || IsDeviceName(part)))
            throw new InvalidDataException("The update archive contains an unsafe Windows file path.");
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;
        return stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }
}
