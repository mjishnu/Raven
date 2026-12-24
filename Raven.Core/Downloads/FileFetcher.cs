using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Core.Jobs;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <param name="Error">Why the file couldn't be fetched, for <see cref="PackageDownloadOutcome.Failed"/>.</param>
internal sealed record FetchResult(PackageDownloadOutcome Outcome, Exception? Error = null);

/// <summary>
/// Puts one planned file on disk over HTTP and checks it against its published digest. Each file is
/// tried up to <see cref="PackageDownloaderOptions.MaxRetriesPerFile"/> times with backoff (or the
/// server's <c>Retry-After</c>), and an attempt with no progress for the stall timeout is aborted
/// and retried. A file that doesn't match its digest is retried, never reported as fetched.
/// </summary>
internal sealed partial class FileFetcher
{
    // Report progress at most every 250ms.
    private const int ProgressThrottleMs = 250;

    // Shared client: reuses pooled CDN connections across the files of an install instead of paying a
    // fresh DNS+TCP+TLS handshake per file. PooledConnectionLifetime bounds DNS staleness for the
    // long-lived client. No overall timeout: the stall timer ends a hung attempt, and a big file
    // legitimately takes long. Uses the proxy chosen in Settings.
    private static readonly HttpClient s_http = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), Proxy = ProxyManager.SharedProxy }
    )
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly ILogger<FileFetcher> _logger;
    private readonly TimeProvider _time;
    private readonly int _maxAttempts;
    private readonly TimeSpan _stallTimeout;
    private readonly TimeSpan _maxBackoff;

    public FileFetcher(IOptions<PackageDownloaderOptions> options, ILogger<FileFetcher> logger, TimeProvider time)
    {
        var o = options.Value;
        ArgumentOutOfRangeException.ThrowIfLessThan(o.MaxRetriesPerFile, 1, nameof(options));
        _logger = logger;
        _time = time;
        _maxAttempts = o.MaxRetriesPerFile;
        _stallTimeout = o.StallTimeout;
        _maxBackoff = o.MaxBackoff;
    }

    /// <summary>
    /// IProgress that invokes the handler synchronously on the reporting thread, so the
    /// 250ms throttle short-circuits before any work is done.
    /// </summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    public async Task<FetchResult> FetchAsync(
        PlannedFile file,
        string productId,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        var destinationPath = file.TargetPath;
        var fileName = Path.GetFileName(destinationPath);

        LogDownloadingFile(productId, destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            if (cancellationToken.IsCancellationRequested)
                return new(PackageDownloadOutcome.Cancelled);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var attemptToken = attemptCts.Token;

            // Per-attempt progress tracking, in milliseconds since the attempt started.
            long lastProgressReportMs = -ProgressThrottleMs;
            long lastProgressMs = 0;
            var startTimestamp = _time.GetTimestamp();
            long ElapsedMs() => (long)_time.GetElapsedTime(startTimestamp).TotalMilliseconds;

            var attemptNumber = attempt;
            var attemptGate = new object();
            var attemptActive = true;
            void EndAttempt()
            {
                lock (attemptGate) attemptActive = false;
            }
            using var stallTimer = _time.CreateTimer(
                _ =>
                {
                    try
                    {
                        lock (attemptGate)
                        {
                            if (attemptActive && ElapsedMs() - Interlocked.Read(ref lastProgressMs) >= _stallTimeout.TotalMilliseconds)
                            {
                                LogStalled(productId, fileName, attemptNumber, (int)_stallTimeout.TotalMilliseconds);
                                reporter.Stalled();
                                attemptCts.Cancel();
                            }
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                },
                null,
                _stallTimeout,
                _stallTimeout
            );

            // Long local work (hashing a big file) counts as progress for the stall timer.
            void KeepAlive() => Interlocked.Exchange(ref lastProgressMs, ElapsedMs());

            // Throttled progress: always lets 100% through.
            void ReportProgress(long received, long total)
            {
                var percent = total > 0 ? (int)Math.Clamp(received * 100 / total, 0, 100) : 0;
                var now = ElapsedMs();
                if (percent != 100 && now - Volatile.Read(ref lastProgressReportMs) < ProgressThrottleMs)
                    return;

                Volatile.Write(ref lastProgressReportMs, now);
                Interlocked.Exchange(ref lastProgressMs, now);
                reporter.DownloadProgress(percent, received, total);
            }

            try
            {
                var progress = new SyncProgress<(long bytesDownloaded, long totalBytes)>(p =>
                    ReportProgress(p.bytesDownloaded, p.totalBytes));

                var usedDelta = File.Exists(destinationPath)
                    && !string.IsNullOrWhiteSpace(file.Entry.BlockmapUrl)
                    && !string.IsNullOrWhiteSpace(file.Entry.BlockmapCabFileDigest);
                if (usedDelta)
                {
                    await DeltaDownloadHelper
                        .ApplyDeltaUsingBlockmapAsync(
                            s_http,
                            file.Entry.Url,
                            destinationPath,
                            file.Entry.BlockmapUrl!,
                            file.Entry.BlockmapCabFileDigest,
                            file.BlockmapCacheDirectory,
                            attemptToken,
                            progress,
                            KeepAlive
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await DeltaDownloadHelper
                        .DownloadToFileAsync(s_http, file.Entry.Url, destinationPath, attemptToken, progress)
                        .ConfigureAwait(false);
                }

                if (cancellationToken.IsCancellationRequested)
                    return new(PackageDownloadOutcome.Cancelled);

                var verified = await FileHash.MatchesAsync(destinationPath, file.ExpectedHash, KeepAlive, attemptToken).ConfigureAwait(false);
                if (!verified && usedDelta)
                {
                    // A valid-looking map can match stale local bytes, including every block.
                    // Reusing it on every retry would never fetch the independent package payload.
                    await DeltaDownloadHelper.DownloadToFileAsync(s_http, file.Entry.Url, destinationPath, attemptToken, progress)
                        .ConfigureAwait(false);
                    verified = await FileHash.MatchesAsync(destinationPath, file.ExpectedHash, KeepAlive, attemptToken).ConfigureAwait(false);
                }

                // A full payload that doesn't match its published digest is retried, never accepted.
                if (!verified)
                    throw new PackageDownloadException(
                        PackageDownloadFailure.HashMismatch,
                        $"'{fileName}' doesn't match its published hash.");

                return new(PackageDownloadOutcome.Completed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(PackageDownloadOutcome.Cancelled);
            }
            catch (Exception ex) when (attempt < _maxAttempts
                && ex is not HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError
                    and not System.Net.HttpStatusCode.RequestTimeout and not System.Net.HttpStatusCode.TooManyRequests })
            {
                // The attempt is over: its stall timer must not fire during the backoff.
                EndAttempt();
                stallTimer.Dispose();
                var delay = RetryDelay(ex, attempt, _maxBackoff, _time.GetUtcNow());
                LogRetrying(ex, productId, fileName, attempt, _maxAttempts, (int)delay.TotalMilliseconds);
                reporter.RetryScheduled(attempt + 1, _maxAttempts);

                try
                {
                    await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new(PackageDownloadOutcome.Cancelled);
                }
            }
            catch (Exception ex)
            {
                LogFailed(ex, productId, fileName, attempt);
                return new(
                    PackageDownloadOutcome.Failed,
                    ex is OperationCanceledException
                        ? new PackageDownloadException(PackageDownloadFailure.Stalled, "The download stalled.")
                        : ex);
            }
            finally
            {
                // Dispose alone does not wait for an already queued timer callback.
                EndAttempt();
            }
        }

        throw new UnreachableException("The last attempt returns.");
    }

    /// <summary>
    /// How long to wait before the next attempt: the server's <c>Retry-After</c> when it gave one (at
    /// most the maximum backoff), else exponential backoff with a little jitter to avoid a thundering herd.
    /// </summary>
    internal static TimeSpan RetryDelay(Exception error, int attempt, TimeSpan maxBackoff, DateTimeOffset now)
    {
        if (error is HttpStatusException { RetryAfter: { } retryAfter })
        {
            var wait = retryAfter.Delta ?? (retryAfter.Date - now);
            if (wait is { } serverWait && serverWait > TimeSpan.Zero)
                return serverWait < maxBackoff ? serverWait : maxBackoff;
        }

        var backoff = TimeSpan.FromMilliseconds(Math.Min(maxBackoff.TotalMilliseconds, 1000 * Math.Pow(2, attempt - 1)));
        return backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Downloading {ProductId}: {Path}")]
    private partial void LogDownloadingFile(string productId, string path);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Download attempt {Attempt}/{MaxAttempts} of {File} ({ProductId}) failed; retrying in {DelayMs} ms")]
    private partial void LogRetrying(Exception exception, string productId, string file, int attempt, int maxAttempts, int delayMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Download of {File} ({ProductId}) stalled on attempt {Attempt}: no progress for {TimeoutMs} ms")]
    private partial void LogStalled(string productId, string file, int attempt, int timeoutMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "Download of {File} ({ProductId}) failed after {Attempts} attempts")]
    private partial void LogFailed(Exception exception, string productId, string file, int attempts);
}
