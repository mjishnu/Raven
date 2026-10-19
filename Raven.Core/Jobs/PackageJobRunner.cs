using Microsoft.Extensions.Logging;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using StoreListings.Library;

namespace Raven.Core.Jobs;

/// <summary>
/// The one fetch → download → install pipeline. Used by AppPage's Install button, the Updates
/// page and (later) the background auto-updater; each passes its own <see cref="IPackageJobReporter"/>.
/// </summary>
public sealed class PackageJobRunner
{
    private const int InstallProgressThrottleMs = 100;

    private readonly IDownloadUrlResolver _resolver;
    private readonly IPackageDownloader _downloader;
    private readonly IPackageInstaller _installer;
    private readonly IDownloadRecordStore _records;
    private readonly ILogger<PackageJobRunner> _logger;
    private readonly Raven.Core.Packages.IPackageRegistrationState _registration;

    public PackageJobRunner(
        IDownloadUrlResolver resolver,
        IPackageDownloader downloader,
        IPackageInstaller installer,
        IDownloadRecordStore records,
        ILogger<PackageJobRunner> logger,
        Raven.Core.Packages.IPackageRegistrationState registration
    )
    {
        _resolver = resolver;
        _downloader = downloader;
        _installer = installer;
        _records = records;
        _logger = logger;
        _registration = registration;
    }

    /// <summary>Resolves, downloads and (unless the request says otherwise) installs the product.</summary>
    public Task<PackageJobResult> RunAsync(
        PackageJobRequest request,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    ) =>
        RunJobAsync(
            PackageJobStage.Resolve,
            stage => FetchAndInstallAsync(request, reporter, stage, cancellationToken),
            reporter,
            cancellationToken
        );

    /// <summary>
    /// Installs the files already downloaded for the product, without resolving or downloading
    /// again (a retry after a failed install). Reports like the install stage of <see cref="RunAsync"/>.
    /// </summary>
    public Task<PackageJobResult> InstallDownloadedAsync(
        PackageJobRequest request,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    ) =>
        RunJobAsync(
            PackageJobStage.Install,
            _ => InstallRecordedFilesAsync(request, reporter, cancellationToken),
            reporter,
            cancellationToken
        );

    /// <summary>
    /// Runs a job and always ends it with <see cref="IPackageJobReporter.Finished"/>. Anything that
    /// escapes the job (a resolver or downloader fault, or a faulty reporter or record store) ends it
    /// in the stage it was in.
    /// </summary>
    private static async Task<PackageJobResult> RunJobAsync(
        PackageJobStage firstStage,
        Func<StageTracker, Task<PackageJobResult>> job,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        var stage = new StageTracker { Current = firstStage };
        PackageJobResult result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var cancelReport = cancellationToken.Register(reporter.CancellationRequested);
            result = await job(stage).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new(PackageJobOutcome.Cancelled, stage.Current);
        }
        catch (Exception ex)
        {
            result = new(PackageJobOutcome.Failed, stage.Current, Error: ex, Unexpected: true);
        }

        reporter.Finished(result);
        return result;
    }

    private async Task<PackageJobResult> FetchAndInstallAsync(
        PackageJobRequest request,
        IPackageJobReporter reporter,
        StageTracker stage,
        CancellationToken cancellationToken
    )
    {
        // ── Resolve ──────────────────────────────────────────────
        DownloadUrlResolution resolution;
        try
        {
            reporter.ResolveStarted();
            resolution = await _resolver
                .ResolveAsync(
                    request.ProductId,
                    request.InstallerType,
                    request.Market,
                    request.Language,
                    request.IgnoreDependencyFilter,
                    request.ArchRid,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            reporter.ResolveEnded();
        }

        // A cancel that landed while resolving wins over whatever the resolver returned.
        cancellationToken.ThrowIfCancellationRequested();

        if (resolution.Entry is not { } entry)
            return new(PackageJobOutcome.Failed, PackageJobStage.Resolve, ResolveFailure: resolution.Failure);

        // ── Download ─────────────────────────────────────────────
        stage.Current = PackageJobStage.Download;
        var record = EnsureRecord(request);
        var download = await _downloader
            .DownloadAsync(entry, record, reporter, cancellationToken)
            .ConfigureAwait(false);

        switch (download.Outcome)
        {
            case PackageDownloadOutcome.Cancelled:
                return new(PackageJobOutcome.Cancelled, PackageJobStage.Download);
            case PackageDownloadOutcome.Failed:
                return new(PackageJobOutcome.Failed, PackageJobStage.Download, Error: download.Error);
        }

        // Unpackaged installers are launched by the UI; download-only stops here.
        if (request.DownloadOnly || request.InstallerType == InstallerType.Unpackaged)
            return new(PackageJobOutcome.Completed, PackageJobStage.Download);

        // ── Install ──────────────────────────────────────────────
        stage.Current = PackageJobStage.Install;
        reporter.InstallStarted();

        var mainPackagePath = download.MainPackagePath;
        if (string.IsNullOrWhiteSpace(mainPackagePath) || !File.Exists(mainPackagePath))
            return MissingMainPackage();

        PruneStaleDependencies(record, download);

        var dependencyPaths = download.CurrentDependencyPaths
            .Where(p => !string.Equals(p, mainPackagePath, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return await InstallAsync(request, record, mainPackagePath, dependencyPaths, reporter, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PackageJobResult> InstallRecordedFilesAsync(
        PackageJobRequest request,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        reporter.InstallStarted();

        var record = EnsureRecord(request);
        var files = record.Files.Where(f => File.Exists(f.Path)).ToList();
        var mainPackagePath = files.FirstOrDefault(f => f.IsMainPackage)?.Path;

        if (mainPackagePath is null)
            return MissingMainPackage();

        var dependencyPaths = files.Where(f => !f.IsMainPackage).Select(f => f.Path).ToList();

        return await InstallAsync(request, record, mainPackagePath, dependencyPaths, reporter, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PackageJobResult> InstallAsync(
        PackageJobRequest request,
        DownloadRecordSnapshot record,
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        // Read before installing, so a cancel can tell whether this install still went through.
        var versionBefore = await _installer
            .GetInstalledVersionAsync(record.PackageFamilyName, CancellationToken.None)
            .ConfigureAwait(false);
        try
        {
            var outcome = await _installer
                .InstallAsync(
                    mainPackagePath,
                    dependencyPaths,
                    new InstallProgressThrottle(reporter),
                    request.Install,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: outcome);
        }
        catch (OperationCanceledException)
        {
            // Near 100% the deployment may finish despite the cancel. It did if the installed version
            // changed; an update leaves the old version installed when it is really cancelled. (A
            // reinstall of the same version that completed anyway reports Cancelled.)
            if (!string.IsNullOrWhiteSpace(record.PackageFamilyName)
                && _registration.IsRegistrationPending(record.PackageFamilyName))
                return new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.RegistrationDeferred);

            var versionAfter = await _installer
                .GetInstalledVersionAsync(record.PackageFamilyName, CancellationToken.None)
                .ConfigureAwait(false);
            return versionAfter is not null && versionAfter != versionBefore
                ? new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered)
                : new(PackageJobOutcome.Cancelled, PackageJobStage.Install);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Install failed in download flow | ProductId={ProductId} | MainPackage={MainPackagePath} | Dependencies={DependencyCount}",
                request.ProductId,
                mainPackagePath,
                dependencyPaths.Count
            );
            return new(PackageJobOutcome.Failed, PackageJobStage.Install, Error: ex);
        }
    }

    private static PackageJobResult MissingMainPackage() =>
        new(
            PackageJobOutcome.Failed,
            PackageJobStage.Install,
            Error: new PackageDownloadException(PackageDownloadFailure.MissingPackage, "The downloaded main package is missing.")
        );

    /// <summary>The job's record, created from the request when the product has none.</summary>
    private DownloadRecordSnapshot EnsureRecord(PackageJobRequest request) =>
        _records.EnsureRecord(
            request.ProductId,
            string.IsNullOrWhiteSpace(request.Title) ? request.ProductId : request.Title,
            request.InstallerType,
            request.PackageFamilyName
        );

    /// <summary>
    /// Deletes previously downloaded dependencies that are no longer part of this download, so a
    /// force-install retry (which reuses the saved files) stays consistent and the Dependencies folder
    /// doesn't accumulate unused packages. The record (as read before the download) names them; the
    /// download has already dropped them from the record.
    /// </summary>
    private void PruneStaleDependencies(DownloadRecordSnapshot record, PackageDownloadResult download)
    {
        var current = new HashSet<string>(download.CurrentDependencyPaths, StringComparer.OrdinalIgnoreCase);

        foreach (var stale in record.Files.Select(f => f.Path))
        {
            if (string.IsNullOrWhiteSpace(stale) || current.Contains(stale))
                continue;
            if (!string.Equals(Path.GetDirectoryName(stale), download.DependenciesDirectory, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (File.Exists(stale))
                    File.Delete(stale);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete stale dependency {Path}", stale);
            }
        }
    }

    /// <summary>The stage a running job is in, so a fault can be attributed to it.</summary>
    private sealed class StageTracker
    {
        public PackageJobStage Current { get; set; }
    }

    /// <summary>Forwards install progress, skipping repeats and updates closer than 100 ms (100% always passes).</summary>
    private sealed class InstallProgressThrottle(IPackageJobReporter reporter) : IProgress<int>
    {
        private int _lastPercent = -1;
        private long _lastReportMs;

        public void Report(int value)
        {
            var percent = Math.Clamp(value, 0, 100);
            var now = Environment.TickCount64;

            if (percent != 100 && percent == _lastPercent)
                return;
            if (percent != 100 && now - _lastReportMs < InstallProgressThrottleMs)
                return;

            _lastPercent = percent;
            _lastReportMs = now;
            reporter.InstallProgress(percent);
        }
    }
}
