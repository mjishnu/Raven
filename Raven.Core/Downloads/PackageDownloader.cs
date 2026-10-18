using System.ComponentModel;
using System.Runtime.ExceptionServices;
using Downloader;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Core.Jobs;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>
/// Downloads a resolved file tree (dependencies first) into one folder per app under
/// <see cref="PackageDownloaderOptions.DownloadsRoot"/>. Files whose stored hash matches the
/// published digest are reused; otherwise a block-map delta is applied when available, else a
/// full download. Each file is retried with backoff, and an attempt with no progress for the
/// stall timeout is aborted and retried.
/// </summary>
public sealed partial class PackageDownloader : IPackageDownloader
{
    // Report progress at most every 250ms.
    private const int ProgressThrottleMs = 250;

    // Block-map CAB and XML caches live next to the files they describe, so removing an app's
    // download removes them too.
    private const string BlockmapCacheFolderName = ".blockmaps";

    // Shared client for blockmap/delta downloads: reuses pooled CDN connections across
    // files of an install instead of paying a fresh DNS+TCP+TLS handshake per file.
    // PooledConnectionLifetime bounds DNS staleness for the long-lived client.
    private static readonly HttpClient s_deltaHttpClient = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }
    );

    private readonly IDownloadRecordStore _records;
    private readonly ILogger<PackageDownloader> _logger;
    private readonly TimeProvider _time;
    private readonly string _downloadsRoot;
    private readonly int _maxRetriesPerFile;
    private readonly int _noProgressTimeoutMs;
    private readonly int _maxBackoffMs;

    public PackageDownloader(
        IDownloadRecordStore records,
        IOptions<PackageDownloaderOptions> options,
        ILogger<PackageDownloader> logger,
        TimeProvider time)
    {
        var o = options.Value;
        ArgumentException.ThrowIfNullOrWhiteSpace(o.DownloadsRoot, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(o.MaxRetriesPerFile, 1, nameof(options));
        _records = records;
        _logger = logger;
        _time = time;
        _downloadsRoot = o.DownloadsRoot;
        _maxRetriesPerFile = o.MaxRetriesPerFile;
        _noProgressTimeoutMs = (int)o.StallTimeout.TotalMilliseconds;
        _maxBackoffMs = (int)o.MaxBackoff.TotalMilliseconds;
    }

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
        DownloadRecordSnapshot record,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        var productId = record.ProductId;
        var isUnpackaged = record.InstallerType == InstallerType.Unpackaged;

        var appFolderName = SanitizeFolderName(record.Title);
        if (string.IsNullOrWhiteSpace(appFolderName))
            appFolderName = productId;

        var baseDownloadDir = Path.Combine(_downloadsRoot, appFolderName);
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
        _records.DownloadStarted(productId, baseDownloadDir, expectedPaths);

        reporter.DownloadStarted(totalFiles);

        bool cancelled = false;
        Exception? error = null;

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
                var storedHash = _records.GetFileHash(productId, destinationPath);
                localMatches =
                    !string.IsNullOrWhiteSpace(storedHash)
                    && string.Equals(storedHash.Trim(), expectedHash.Trim(), StringComparison.OrdinalIgnoreCase);

                if (localMatches)
                {
                    _records.FileVerified(productId, destinationPath, storedHash, isMain);
                    continue;
                }
            }

            LogDownloadingFile(productId, destinationPath);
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

                // Per-attempt progress tracking, in milliseconds since the attempt started.
                long lastProgressReportMs = -ProgressThrottleMs;
                long lastProgressTicks = 0;
                long startTimestamp = _time.GetTimestamp();
                long ElapsedMs() => (long)_time.GetElapsedTime(startTimestamp).TotalMilliseconds;
                long receivedBytes = 0;
                long totalBytes = 0;

                if (attempt > 1)
                    reporter.RetryScheduled(attempt, _maxRetriesPerFile);

                using var stallTimer = _time.CreateTimer(
                    _ =>
                    {
                        try
                        {
                            var elapsed = ElapsedMs();
                            var last = Interlocked.Read(ref lastProgressTicks);
                            if (elapsed - last >= _noProgressTimeoutMs)
                            {
                                LogStalled(productId, Path.GetFileName(destinationPath), attempt, _noProgressTimeoutMs);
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
                    TimeSpan.FromMilliseconds(_noProgressTimeoutMs),
                    TimeSpan.FromMilliseconds(_noProgressTimeoutMs)
                );

                // Long local work (hashing a big file) counts as progress for the stall timer.
                void KeepAlive() => Interlocked.Exchange(ref lastProgressTicks, ElapsedMs());

                // Throttled progress: always lets 100% through.
                void ReportProgress(int percent, long received, long total)
                {
                    long now = ElapsedMs();
                    if (percent != 100 && now - Volatile.Read(ref lastProgressReportMs) < ProgressThrottleMs)
                        return;

                    Volatile.Write(ref lastProgressReportMs, now);
                    Interlocked.Exchange(ref lastProgressTicks, now);
                    reporter.DownloadProgress(percent, received, total);
                }

                try
                {
                    // If we're about to (re)download/patch this file, clear any previously
                    // persisted hash. Otherwise a past successful hash can survive into a
                    // new partial/failed attempt and cause a false cache hit later.
                    _records.ForgetFile(productId, destinationPath);

                    var canUseBlockmapDelta =
                        !localMatches
                        && !string.IsNullOrWhiteSpace(file.BlockmapUrl)
                        && !string.IsNullOrWhiteSpace(file.BlockmapCabFileDigest);

                    // Delta helper is also used as the fallback full-download path when no local file exists yet.
                    // This ensures the blockmap/cab cache is written and allows retries to resume.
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
                                Path.Combine(baseDownloadDir, BlockmapCacheFolderName, Path.GetFileName(destinationPath)),
                                attemptToken,
                                deltaProgress,
                                KeepAlive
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

                    // A file that doesn't match its published digest is retried, never recorded.
                    if (!await FileHash.MatchesAsync(destinationPath, expectedHash, KeepAlive, attemptToken).ConfigureAwait(false))
                        throw new PackageDownloadException(
                            PackageDownloadFailure.HashMismatch,
                            $"'{Path.GetFileName(destinationPath)}' doesn't match its published hash.");

                    // Only persist the hash now that the file is confirmed on disk.
                    // Storing it earlier risks writing to JSON before completion,
                    // which would cause the integrity-cache check to skip
                    // re-downloading a partially written file.
                    _records.FileVerified(productId, destinationPath, expectedHash, isMain);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (attempt < _maxRetriesPerFile)
                {
                    var delayMs = GetRetryDelayMs(attempt, _maxBackoffMs);
                    LogRetrying(ex, productId, Path.GetFileName(destinationPath), attempt, _maxRetriesPerFile, delayMs);
                    reporter.RetryScheduled(attempt, _maxRetriesPerFile);

                    try
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _time, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    error = ex is OperationCanceledException
                        ? new PackageDownloadException(PackageDownloadFailure.Stalled, "The download stalled.")
                        : ex;
                    LogFailed(ex, productId, Path.GetFileName(destinationPath), attempt);
                    break;
                }
            }

            if (cancelled || error is not null)
                break;
        }

        if (cancelled)
            return new(PackageDownloadOutcome.Cancelled, baseDownloadDir, depsDownloadDir, []);

        if (error is not null)
            return new(PackageDownloadOutcome.Failed, baseDownloadDir, depsDownloadDir, [], Error: error);

        reporter.DownloadCompleted();

        var currentDependencyPaths = flattened
            .Where(f => !f.Url.Equals(mainUrl, StringComparison.OrdinalIgnoreCase))
            .Select(TargetPath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new(
            PackageDownloadOutcome.Completed,
            baseDownloadDir,
            depsDownloadDir,
            currentDependencyPaths,
            MainPackagePath: TargetPath(entry)
        );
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

            // Retries belong to the caller's loop, which has backoff, a stall timer and fresh error
            // reporting. The library's own default retries mid-stream failures silently, so the
            // real error surfaced only as a stall, still using the same (possibly expired) URL.
            MaxTryAgainOnFailure = 0,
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

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Downloading {ProductId}: {Path}")]
    private partial void LogDownloadingFile(string productId, string path);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Download attempt {Attempt}/{MaxAttempts} of {File} ({ProductId}) failed; retrying in {DelayMs} ms")]
    private partial void LogRetrying(Exception exception, string productId, string file, int attempt, int maxAttempts, int delayMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Download of {File} ({ProductId}) stalled on attempt {Attempt}: no progress for {TimeoutMs} ms")]
    private partial void LogStalled(string productId, string file, int attempt, int timeoutMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "Download of {File} ({ProductId}) failed after {Attempts} attempts")]
    private partial void LogFailed(Exception exception, string productId, string file, int attempts);

    // Exponential backoff with a small jitter to avoid a thundering herd. (A Retry-After branch here
    // tested WebException, which the HttpClient-based engines never throw; C1's single engine can read
    // Retry-After from the response.)
    private static int GetRetryDelayMs(int attempt, int maxBackoffMs) =>
        (int)Math.Min(maxBackoffMs, 1000 * Math.Pow(2, attempt - 1)) + Random.Shared.Next(0, 500);
}
