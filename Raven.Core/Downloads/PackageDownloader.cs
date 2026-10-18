using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using Downloader;
using Raven.Core.Jobs;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>
/// Downloads a resolved file tree (dependencies first) into
/// <c>%LOCALAPPDATA%\Raven\Downloads\&lt;app title&gt;</c>. Files whose stored hash matches the
/// published digest are reused; otherwise a block-map delta is applied when available, else a
/// full download. Each file is retried with backoff, and an attempt with no progress for the
/// stall timeout is aborted and retried.
/// </summary>
public sealed class PackageDownloader : IPackageDownloader
{
    private const int DefaultMaxRetriesPerFile = 5;
    private const int DefaultNoProgressTimeoutMs = 60_000;
    private const int DefaultMaxBackoffMs = 30_000;

    // Report progress at most every 250ms.
    private const int ProgressThrottleMs = 250;

    // Shared client for blockmap/delta downloads: reuses pooled CDN connections across
    // files of an install instead of paying a fresh DNS+TCP+TLS handshake per file.
    // PooledConnectionLifetime bounds DNS staleness for the long-lived client.
    private static readonly HttpClient s_deltaHttpClient = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }
    );

    private readonly IDownloadRecordStore _records;
    private readonly string _downloadsRoot;
    private readonly int _maxRetriesPerFile;
    private readonly int _noProgressTimeoutMs;
    private readonly int _maxBackoffMs;

    public PackageDownloader(IDownloadRecordStore records)
        : this(records, DefaultDownloadsRoot, DefaultMaxRetriesPerFile, DefaultNoProgressTimeoutMs, DefaultMaxBackoffMs)
    {
    }

    internal PackageDownloader(
        IDownloadRecordStore records,
        string downloadsRoot,
        int maxRetriesPerFile,
        int noProgressTimeoutMs,
        int maxBackoffMs
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetriesPerFile, 1);
        _records = records;
        _downloadsRoot = downloadsRoot;
        _maxRetriesPerFile = maxRetriesPerFile;
        _noProgressTimeoutMs = noProgressTimeoutMs;
        _maxBackoffMs = maxBackoffMs;
    }

    /// <summary><c>%LOCALAPPDATA%\Raven\Downloads</c>.</summary>
    public static string DefaultDownloadsRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Raven",
        "Downloads"
    );

    /// <summary>
    /// IProgress that invokes the handler synchronously on the reporting thread, so the
    /// 250ms throttle short-circuits before any work is done.
    /// </summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    public async Task<PackageDownloadResult> DownloadAsync(
        FileEntry entry,
        string productId,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        var record = _records.GetRecord(productId);
        if (record is null)
            return new(PackageDownloadOutcome.Failed, string.Empty, string.Empty, []);

        var isUnpackaged = record.InstallerType == InstallerType.Unpackaged;

        var appFolderName = SanitizeFolderName(record.Title);
        if (string.IsNullOrWhiteSpace(appFolderName))
            appFolderName = productId;

        var baseDownloadDir = Path.Combine(_downloadsRoot, appFolderName);
        _records.SetDownloadPath(productId, baseDownloadDir);

        var depsDownloadDir = Path.Combine(baseDownloadDir, "Dependencies");

        // Flatten dependencies (dependencies first), skipping duplicates by URL
        var flattened = new List<FileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(FileEntry node)
        {
            if (node.Dependencies != null)
            {
                foreach (var dep in node.Dependencies)
                    Visit(dep);
            }

            if (seen.Add(node.Url))
                flattened.Add(node);
        }

        Visit(entry);

        var totalFiles = Math.Max(1, flattened.Count);
        var mainUrl = entry.Url;

        string TargetPath(FileEntry file) =>
            Path.Combine(
                file.Url.Equals(mainUrl, StringComparison.OrdinalIgnoreCase) ? baseDownloadDir : depsDownloadDir,
                Path.GetFileName(file.FileName)
            );

        var expectedPaths = flattened.Select(TargetPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _records.RemoveObsoleteFileEntries(productId, expectedPaths);

        reporter.DownloadStarted(totalFiles);

        bool cancelled = false;
        bool hadError = false;

        for (int i = 0; i < flattened.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            reporter.FileStarted(i + 1, totalFiles);

            var file = flattened[i];
            var isMain = file.Url.Equals(mainUrl, StringComparison.OrdinalIgnoreCase);
            var destinationPath = TargetPath(file);

            var localExists = File.Exists(destinationPath);
            var localMatches = false;

            // Hash-based caching:
            // - Packaged: compare FE3 SHA1 digest
            // - Unpackaged: compare SHA256 when provided
            var expectedHash = isUnpackaged ? file.Sha256 : file.Digest;
            if (localExists && !string.IsNullOrWhiteSpace(expectedHash))
            {
                var storedHash = _records.GetDownloadedFileHash(productId, destinationPath);
                localMatches =
                    !string.IsNullOrWhiteSpace(storedHash)
                    && string.Equals(storedHash.Trim(), expectedHash.Trim(), StringComparison.OrdinalIgnoreCase);

                if (localMatches)
                {
                    _records.AddDownloadedFile(productId, destinationPath, hash: null, isMain);
                    continue;
                }
            }

            Debug.WriteLine(destinationPath);
            var destinationDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destinationDir) && !Directory.Exists(destinationDir))
                Directory.CreateDirectory(destinationDir);

            for (int attempt = 1; attempt <= _maxRetriesPerFile; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var attemptToken = attemptCts.Token;

                // Per-attempt progress tracking
                long lastProgressReportMs = 0;
                long lastProgressTicks = 0;
                long startTicks = Environment.TickCount64;
                long receivedBytes = 0;
                long totalBytes = 0;

                if (attempt > 1)
                    reporter.RetryScheduled(attempt, _maxRetriesPerFile);

                using var stallTimer = new Timer(
                    _ =>
                    {
                        try
                        {
                            var elapsed = Environment.TickCount64 - startTicks;
                            var last = Interlocked.Read(ref lastProgressTicks);
                            if (elapsed - last >= _noProgressTimeoutMs)
                            {
                                reporter.Stalled();
                                attemptCts.Cancel();
                            }
                        }
                        catch
                        {
                            // ignore
                        }
                    },
                    null,
                    _noProgressTimeoutMs,
                    _noProgressTimeoutMs
                );

                // Throttled progress: always lets 100% through.
                void ReportProgress(int percent, long received, long total)
                {
                    long now = Environment.TickCount64;
                    if (percent != 100 && now - Volatile.Read(ref lastProgressReportMs) < ProgressThrottleMs)
                        return;

                    Volatile.Write(ref lastProgressReportMs, now);
                    Interlocked.Exchange(ref lastProgressTicks, now - startTicks);
                    reporter.DownloadProgress(percent, received, total);
                }

                try
                {
                    // If we're about to (re)download/patch this file, clear any previously
                    // persisted hash. Otherwise a past successful hash can survive into a
                    // new partial/failed attempt and cause a false cache hit later.
                    _records.ClearDownloadedFileHash(productId, destinationPath);
                    _records.RemoveDownloadedFileEntry(productId, destinationPath);

                    var canUseBlockmapDelta =
                        !localMatches
                        && !string.IsNullOrWhiteSpace(file.BlockmapUrl)
                        && !string.IsNullOrWhiteSpace(file.BlockmapCabFileDigest);

                    // Delta helper is also used as the fallback full-download path when no local file exists yet.
                    // This ensures blockmap/cab cache is written to temp and allows retries to resume.
                    if (canUseBlockmapDelta)
                    {
                        var deltaProgress = new SyncProgress<(long bytesDownloaded, long totalBytes)>(p =>
                        {
                            int percent = p.totalBytes > 0
                                ? (int)Math.Clamp(p.bytesDownloaded * 100 / p.totalBytes, 0, 100)
                                : 0;
                            ReportProgress(percent, p.bytesDownloaded, p.totalBytes);
                        });

                        await DeltaDownloadHelper
                            .ApplyDeltaUsingBlockmapAsync(
                                s_deltaHttpClient,
                                file.Url,
                                destinationPath,
                                file.BlockmapUrl!,
                                file.BlockmapCabFileDigest,
                                attemptToken,
                                deltaProgress
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await DownloadFileAsync(
                                file.Url,
                                destinationPath,
                                attemptToken,
                                onTotalBytesKnown: total => Interlocked.Exchange(ref totalBytes, total),
                                onBytesReceived: received => Interlocked.Exchange(ref receivedBytes, received),
                                onProgressChanged: progress =>
                                    ReportProgress(
                                        (int)Math.Clamp(progress, 0, 100),
                                        Interlocked.Read(ref receivedBytes),
                                        Interlocked.Read(ref totalBytes)
                                    )
                            )
                            .ConfigureAwait(false);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    // Only persist the hash now that the file is confirmed on disk.
                    // Storing it earlier risks writing to JSON before completion,
                    // which would cause the integrity-cache check to skip
                    // re-downloading a partially written file.
                    _records.AddDownloadedFile(productId, destinationPath, expectedHash, isMain);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (attempt < _maxRetriesPerFile)
                {
                    var delayMs = GetRetryDelayMs(ex, attempt, _maxBackoffMs);
                    reporter.RetryScheduled(attempt, _maxRetriesPerFile);

                    try
                    {
                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    hadError = true;
                    _records.SetLastError(
                        productId,
                        ex is OperationCanceledException
                            ? new PackageDownloadException(PackageDownloadFailure.Stalled, "The download stalled.")
                            : ex
                    );
                    break;
                }
            }

            if (cancelled || hadError)
                break;
        }

        if (cancelled)
            return new(PackageDownloadOutcome.Cancelled, baseDownloadDir, depsDownloadDir, []);

        if (hadError)
            return new(PackageDownloadOutcome.Failed, baseDownloadDir, depsDownloadDir, []);

        reporter.DownloadCompleted();

        // Persist the final download state.
        _records.Flush();

        var currentDependencyPaths = flattened
            .Where(f => !f.Url.Equals(mainUrl, StringComparison.OrdinalIgnoreCase))
            .Select(TargetPath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new(PackageDownloadOutcome.Completed, baseDownloadDir, depsDownloadDir, currentDependencyPaths);
    }

    private static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        CancellationToken token,
        Action<long> onTotalBytesKnown,
        Action<long> onBytesReceived,
        Action<double> onProgressChanged
    )
    {
        var config = new DownloadConfiguration
        {
            // CRITICAL for large files: Disable parallel chunking.
            // With ParallelDownload=true, the library holds chunk data in memory before merging.
            // For a 2GB file with 2 chunks, that's 2x1GB buffers causing severe memory pressure.
            // Sequential download uses much less memory and avoids the merge step entirely.
            ParallelDownload = false,
            ChunkCount = 1,
            ParallelCount = 1,

            // Smaller buffer reduces memory footprint per download.
            // 64KB is a good balance between throughput and memory usage.
            BufferBlockSize = 64 * 1024,

            MaximumBytesPerSecond = 0,

            // Cap the in-memory write-ahead buffer. Without this the library's
            // memory queue is unbounded, so a fast network races ahead of the disk
            // writer and accumulates most of the file in RAM — a spike that never
            // drops after the download (lands on the LOH). 16 MB is ample headroom
            // for a sequential, single-chunk download and keeps the footprint flat.
            MaximumMemoryBufferBytes = 16 * 1024 * 1024,

            // Do NOT enable live streaming: it makes the library retain the whole
            // downloaded payload in memory to expose it as a MemoryStream. We only
            // write to disk and read byte *counts* for progress — the live stream is
            // never consumed, so enabling it would just hold ~the entire file in RAM.
            EnableLiveStreaming = false,
        };

        using var svc = new DownloadService(config);

        long lastReceivedBytes = 0;
        long lastTotalBytes = 0;
        svc.DownloadProgressChanged += (_, e) =>
        {
            // The event fires per buffer block (~64KB); the total only changes once per
            // attempt, so gate the callback on change instead of invoking it every block.
            if (e.TotalBytesToReceive > 0 && e.TotalBytesToReceive != lastTotalBytes)
            {
                lastTotalBytes = e.TotalBytesToReceive;
                onTotalBytesKnown(e.TotalBytesToReceive);
            }

            // e.ReceivedBytesSize is cumulative bytes received.
            if (e.ReceivedBytesSize >= 0 && e.ReceivedBytesSize != lastReceivedBytes)
            {
                lastReceivedBytes = e.ReceivedBytesSize;
                onBytesReceived(e.ReceivedBytesSize);
            }

            onProgressChanged(e.ProgressPercentage);
        };

        // Downloader reports failures and cancellation through DownloadFileCompleted instead of
        // throwing. Turn them into exceptions so the caller's retry, stall and cancel handling
        // runs — otherwise a failed or partial file would be recorded as complete.
        AsyncCompletedEventArgs? completion = null;
        svc.DownloadFileCompleted += (_, e) => completion = e;

        await svc.DownloadFileTaskAsync(url, destinationPath, token).ConfigureAwait(false);

        if (completion?.Error is { } error)
            ExceptionDispatchInfo.Throw(error);
        if (completion?.Cancelled == true)
            throw new OperationCanceledException(token);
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

    private static int GetRetryDelayMs(Exception ex, int attempt, int maxBackoffMs)
    {
        var baseDelayMs = (int)Math.Min(maxBackoffMs, 1000 * Math.Pow(2, attempt - 1));

        if (ex is WebException webEx && webEx.Response is HttpWebResponse resp)
        {
            // Honor Retry-After when present (common for 429/503).
            var retryAfter = resp.Headers["Retry-After"];
            if (int.TryParse(retryAfter, out var seconds) && seconds > 0)
            {
                return (int)Math.Min(maxBackoffMs, seconds * 1000);
            }
        }

        // Add small jitter to avoid thundering herd.
        return baseDelayMs + Random.Shared.Next(0, 500);
    }
}
