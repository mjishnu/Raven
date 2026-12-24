using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Raven.Core.Downloads;

public static class DeltaDownloadHelper
{
    private const int MergeGapThresholdBytes = 64 * 1024;

    private sealed class ActivityProgress(Action activity) : IProgress<(long bytesDownloaded, long totalBytes)>
    {
        public void Report((long bytesDownloaded, long totalBytes) value) => activity();
    }

    // A long length: one merged range can cover more than 2 GiB.
    internal sealed record RangePatch(long Offset, long Length);

    public static async Task DownloadToFileAsync(
        HttpClient http,
        string url,
        string destinationPath,
        CancellationToken token,
        IProgress<(long bytesDownloaded, long totalBytes)>? progress = null
    )
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        HttpStatusException.ThrowIfNotSuccess(resp);

        var totalBytes = resp.Content.Headers.ContentLength ?? 0;
        long downloadedBytes = 0;

        var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var srcScope = src.ConfigureAwait(false);
        var dst = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true
        );
        await using var dstScope = dst.ConfigureAwait(false);

        var buffer = new byte[81920];
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            downloadedBytes += read;
            progress?.Report((downloadedBytes, totalBytes));
        }
    }

    public static async Task ApplyDeltaUsingBlockmapAsync(
        HttpClient http,
        string packageUrl,
        string destinationPath,
        string blockmapCabUrl,
        string? blockmapCabFileDigest,
        string cacheRoot,
        CancellationToken token,
        IProgress<(long bytesDownloaded, long totalBytes)>? progress = null,
        Action? onLocalBlockHashed = null
    )
    {
        BlockMap blockMap;
        try
        {
            Directory.CreateDirectory(cacheRoot);

            var cabPath = Path.Combine(cacheRoot, "blockmap.cab");
            var blockmapPath = Path.Combine(cacheRoot, "blockmap.xml");

            async Task<bool> CabMatchesDigestAsync()
            {
                if (string.IsNullOrWhiteSpace(blockmapCabFileDigest))
                    return false;
                if (!File.Exists(cabPath))
                    return false;

                // FE3 gives the digest as base64 of raw SHA1 bytes.
                byte[] serviceBytes;
                try
                {
                    serviceBytes = Convert.FromBase64String(blockmapCabFileDigest);
                }
                catch (FormatException)
                {
                    return false;
                }

                var stream = File.OpenRead(cabPath);
                await using var streamScope = stream.ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    onLocalBlockHashed?.Invoke();
                }
                return hash.GetHashAndReset().AsSpan().SequenceEqual(serviceBytes);
            }

            var cabOk = await CabMatchesDigestAsync().ConfigureAwait(false);
            if (!File.Exists(cabPath) || (!string.IsNullOrWhiteSpace(blockmapCabFileDigest) && !cabOk))
            {
                await DownloadToFileAsync(http, blockmapCabUrl, cabPath, token,
                    onLocalBlockHashed is null ? null : new ActivityProgress(onLocalBlockHashed)).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(blockmapCabFileDigest)
                    && !await CabMatchesDigestAsync().ConfigureAwait(false))
                    throw new InvalidDataException("Downloaded CAB does not match its published digest.");
            }

            // Extract BlockMap.xml from the CAB into the cache folder.
            var xmlPath = await CabExtractor
                    .ExtractFileToTempAsync(cabPath, "BlockMap.xml", blockmapPath, token)
                    .ConfigureAwait(false);

            var xml = await File.ReadAllTextAsync(xmlPath, token).ConfigureAwait(false);
            blockMap = BlockMapReader.Parse(xml);
        }
        catch (Exception error) when (!token.IsCancellationRequested
            && error is CabExtractionException or FormatException or System.Xml.XmlException
                or InvalidDataException or HttpRequestException)
        {
            // Block maps are an optimization; a broken CAB/XML must not prevent a full fetch.
            await DownloadToFileAsync(http, packageUrl, destinationPath, token, progress).ConfigureAwait(false);
            return;
        }

        var (supportsRanges, remoteLength) = await ProbeAsync(http, packageUrl, token).ConfigureAwait(false);
        if (!supportsRanges || remoteLength is null || !File.Exists(destinationPath))
        {
            await DownloadToFileAsync(http, packageUrl, destinationPath, token, progress).ConfigureAwait(false);
            return;
        }

        // FileFetcher verifies either result against the independent published package digest.
        await PatchFileAsync(http, packageUrl, destinationPath, blockMap, remoteLength, token, progress, onLocalBlockHashed)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Brings an existing local file in line with the block map: hashes each local block, downloads
    /// the blocks that differ (merged into few HTTP ranges), checks each against the block map and
    /// writes it in place. A local file longer than the remote one is cut to the remote length.
    /// </summary>
    /// <param name="remoteLength">The remote file's length, when the server reported it.</param>
    /// <param name="onLocalBlockHashed">Called per local block hashed, so a stall timer knows work is happening.</param>
    internal static async Task PatchFileAsync(
        HttpClient http,
        string packageUrl,
        string destinationPath,
        BlockMap blockMap,
        long? remoteLength,
        CancellationToken token,
        IProgress<(long bytesDownloaded, long totalBytes)>? progress = null,
        Action? onLocalBlockHashed = null
    )
    {
        if (remoteLength is null)
        {
            await DownloadToFileAsync(http, packageUrl, destinationPath, token, progress).ConfigureAwait(false);
            return;
        }

        var expectedBlocks = blockMap.BlockHashes.Count;
        if (!IsUsableBlockMap(blockMap, remoteLength.Value))
        {
            await DownloadToFileAsync(http, packageUrl, destinationPath, token, progress).ConfigureAwait(false);
            return;
        }
        var localFileLength = new FileInfo(destinationPath).Length;

        // Compute local SHA256 per block and determine which blocks differ.
        // Blocks beyond the local file length are automatically marked as changed.
        var changed = new List<int>();
        var localFile = new FileStream(
            destinationPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: blockMap.BlockSize,
            useAsync: true
        );
        await using (localFile.ConfigureAwait(false))
        {
            var buffer = new byte[blockMap.BlockSize];
            for (var i = 0; i < expectedBlocks; i++)
            {
                token.ThrowIfCancellationRequested();

                var blockStart = (long)i * blockMap.BlockSize;
                if (blockStart >= localFileLength)
                {
                    // All remaining blocks are beyond the local file; mark them all as changed.
                    for (var j = i; j < expectedBlocks; j++)
                        changed.Add(j);
                    break;
                }

                var read = await ReadExactlyOrLessAsync(localFile, buffer, 0, blockMap.BlockSize, token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    // Unexpected EOF - mark this and all remaining blocks as changed.
                    for (var j = i; j < expectedBlocks; j++)
                        changed.Add(j);
                    break;
                }

                var localHash = SHA256.HashData(buffer.AsSpan(0, read));
                var localB64 = Convert.ToBase64String(localHash);
                if (!string.Equals(localB64, blockMap.BlockHashes[i], StringComparison.Ordinal))
                    changed.Add(i);
                onLocalBlockHashed?.Invoke();
            }
        }

        if (changed.Count == 0)
        {
            // Every block matches; only trailing bytes of an older, longer file may remain.
            await TruncateToAsync(destinationPath, remoteLength).ConfigureAwait(false);
            return;
        }

        var changedSet = new HashSet<int>(changed);

        var patches = BuildMergedPatches(changedSet, expectedBlocks, blockMap.BlockSize, remoteLength);
        long totalRangeBytes = patches.Sum(p => p.Length);

        long downloadedRangeBytes = 0;
        progress?.Report((0, totalRangeBytes));

        var fullDownload = false;
        var patchedFile = new FileStream(
            destinationPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: blockMap.BlockSize,
            useAsync: true
        );
        await using (patchedFile.ConfigureAwait(false))
        {
            var buffer = new byte[blockMap.BlockSize];

            foreach (var patch in patches)
            {
                token.ThrowIfCancellationRequested();

                using var req = new HttpRequestMessage(HttpMethod.Get, packageUrl);
                req.Headers.Range = new RangeHeaderValue(patch.Offset, patch.Offset + patch.Length - 1);

                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                var range = resp.Content.Headers.ContentRange;
                if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent
                    || range?.Unit != "bytes" || range.From != patch.Offset
                    || range.To != patch.Offset + patch.Length - 1 || range.Length != remoteLength)
                {
                    fullDownload = true;
                    break;
                }

                var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var srcScope = src.ConfigureAwait(false);

                var remaining = patch.Length;
                var currentPos = patch.Offset;

                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();

                    var globalBlockIndex = (int)(currentPos / blockMap.BlockSize);
                    var blockOffsetInPatch = (int)(currentPos - ((long)globalBlockIndex * blockMap.BlockSize));
                    var blockRemaining = blockMap.BlockSize - blockOffsetInPatch;

                    var toRead = (int)Math.Min(remaining, blockRemaining);

                    var read = await ReadExactlyOrLessAsync(src, buffer, 0, toRead, token)
                        .ConfigureAwait(false);

                    if (read != toRead)
                        throw new IOException("Unexpected EOF while reading HTTP range response.");

                    // Only validate & patch blocks that were identified as changed.
                    // We still stream the whole merged range to keep HTTP requests low,
                    // but we avoid rewriting unchanged blocks.
                    if (changedSet.Contains(globalBlockIndex))
                    {
                        // Merged ranges are block-aligned, including the clipped final block.
                        var remoteHash = SHA256.HashData(buffer.AsSpan(0, read));
                        if (!string.Equals(Convert.ToBase64String(remoteHash), blockMap.BlockHashes[globalBlockIndex], StringComparison.Ordinal))
                        {
                            fullDownload = true;
                            break;
                        }
                        patchedFile.Position = (long)globalBlockIndex * blockMap.BlockSize;
                        await patchedFile.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }

                    // Even when not writing (merged gap/unchanged block), advance within the range.

                    currentPos += read;
                    remaining -= read;

                    downloadedRangeBytes += read;
                    progress?.Report((downloadedRangeBytes, totalRangeBytes));
                }
                if (fullDownload) break;
            }

            if (!fullDownload && remoteLength is long length && patchedFile.Length > length)
                patchedFile.SetLength(length);
        }
        if (fullDownload)
            await DownloadToFileAsync(http, packageUrl, destinationPath, token, progress).ConfigureAwait(false);
    }

    private static bool IsUsableBlockMap(BlockMap map, long length)
    {
        if (map.BlockSize is <= 0 or > BlockMap.MaxSupportedBlockSize || length <= 0
            || map.BlockHashes.Count != (length - 1) / map.BlockSize + 1)
            return false;
        Span<byte> digest = stackalloc byte[32];
        foreach (var hash in map.BlockHashes)
            if (hash is null || !Convert.TryFromBase64String(hash, digest, out var written) || written != digest.Length)
                return false;
        return true;
    }

    private static async Task TruncateToAsync(string path, long? remoteLength)
    {
        if (remoteLength is not long length)
            return;

        var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 1, useAsync: true);
        await using var fsScope = fs.ConfigureAwait(false);
        if (fs.Length > length)
            fs.SetLength(length);
    }

    internal static List<RangePatch> BuildMergedPatches(
        HashSet<int> changed,
        int expectedBlocks,
        int blockSize,
        long? totalLength
    )
    {
        if (changed.Count == 0)
            return [];

        var ordered = changed.OrderBy(i => i).ToArray();
        var patches = new List<RangePatch>();

        var startIdx = ordered[0];
        var endIdx = ordered[0];

        for (var i = 1; i < ordered.Length; i++)
        {
            var next = ordered[i];

            var endOffsetInclusive = ((long)endIdx * blockSize) + blockSize - 1;
            var nextStart = (long)next * blockSize;
            var gap = nextStart - (endOffsetInclusive + 1);

            if (gap <= MergeGapThresholdBytes)
            {
                endIdx = next;
                continue;
            }

            patches.Add(ToPatch(startIdx, endIdx, expectedBlocks, blockSize, totalLength));
            startIdx = endIdx = next;
        }

        patches.Add(ToPatch(startIdx, endIdx, expectedBlocks, blockSize, totalLength));
        return patches;

        static RangePatch ToPatch(int start, int end, int expectedBlocks, int blockSize, long? totalLength)
        {
            var offset = (long)start * blockSize;
            var endExclusiveByBlocks = Math.Min((long)(end + 1) * blockSize, (long)expectedBlocks * blockSize);
            var endExclusive = totalLength is long total && total > 0
                ? Math.Min(endExclusiveByBlocks, total)
                : endExclusiveByBlocks;
            return new RangePatch(offset, endExclusive - offset);
        }
    }

    private static async Task<(bool SupportsRanges, long? Length)> ProbeAsync(HttpClient http, string url, CancellationToken token)
    {
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is > 0 and var length
                && response.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase))
                return (true, length);
        }
        catch (Exception) when (!token.IsCancellationRequested) { }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var range = response.Content.Headers.ContentRange;
            return response.StatusCode == System.Net.HttpStatusCode.PartialContent
                && range is { Unit: "bytes", From: 0, To: 0, Length: > 0 }
                ? (true, range.Length) : (false, null);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return (false, null); }
    }

    private static async Task<int> ReadExactlyOrLessAsync(
        Stream s,
        byte[] buffer,
        int offset,
        int count,
        CancellationToken token
    )
    {
        var total = 0;
        while (total < count)
        {
            var read = await s.ReadAsync(buffer.AsMemory(offset + total, count - total), token)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }

        return total;
    }

}
