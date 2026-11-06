using System.Xml.Linq;

namespace Raven.Core.Downloads;

public sealed record BlockMap(int BlockSize, IReadOnlyList<string> BlockHashes)
{
    // Bound per-download buffers; larger maps can still use a full transfer.
    internal const int MaxSupportedBlockSize = 16 * 1024 * 1024;
}

public static class BlockMapReader
{
    private static readonly XNamespace Ns =
        "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable";

    public static BlockMap Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var table =
            doc.Root?.Element(Ns + "AppxBlockTable")
            ?? throw new FormatException("Invalid blockmap.xml: missing AppxBlockTable.");

        var blockSizeAttr = table.Attribute("BlockSize")?.Value;
        if (!int.TryParse(blockSizeAttr, out var blockSize) || blockSize is <= 0 or > BlockMap.MaxSupportedBlockSize)
            throw new FormatException("Invalid blockmap.xml: invalid BlockSize.");

        var hashes = table
            .Elements(Ns + "Block")
            .Select(e => e.Attribute("Hash")?.Value is { Length: > 0 } hash
                ? hash : throw new FormatException("Invalid blockmap.xml: missing block hash."))
            .ToList();

        if (hashes.Count == 0)
            throw new FormatException("Invalid blockmap.xml: no blocks.");

        return new BlockMap(blockSize, hashes);
    }
}
