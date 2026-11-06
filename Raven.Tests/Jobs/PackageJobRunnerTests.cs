using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using StoreListings.Library;
using Version = System.Version;

namespace Raven.Tests.Jobs;

public sealed class PackageJobRunnerTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    // ── Resolve stage ─────────────────────────────────────────────

    [Fact]
    public async Task PreCancelledToken_FinishesCancelled_WithoutResolving()
    {
        var result = await _h.RunAsync(cancellationToken: new CancellationToken(canceled: true));

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Cancelled, PackageJobStage.Resolve), result);
        Assert.Equal(["Finished"], _h.Reporter.Calls);
        Assert.False(_h.Resolver.WasCalled);
    }

    [Theory]
    [InlineData("x86")]
    [InlineData(null)]
    public async Task TheRequestedArchitecture_IsResolved(string? archRid)
    {
        await _h.RunAsync(_h.Request with { ArchRid = archRid }, TestContext.Current.CancellationToken);

        Assert.Equal(archRid, _h.Resolver.LastArchRid);
    }

    [Fact]
    public async Task TheRequestedVersionTarget_IsResolved()
    {
        var target = new PackageVersionTarget("update-id", "1.2.3.0", "x86", "App_x86.msix");

        await _h.RunAsync(_h.Request with { VersionTarget = target }, TestContext.Current.CancellationToken);

        Assert.Same(target, _h.Resolver.LastVersionTarget);
    }

    [Fact]
    public async Task ResolveFailure_FinishesFailedWithReason_AndNeverDownloads()
    {
        _h.Resolver.Reason = DownloadUrlFailureReason.ArchitectureIncompatible;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Resolve, DownloadUrlFailureReason.ArchitectureIncompatible),
            result);
        Assert.Equal(["ResolveStarted", "ResolveEnded", "Finished"], _h.Reporter.Calls);
        Assert.False(_h.Downloader.WasCalled);
    }

    [Fact]
    public async Task ResolverCancelled_FinishesCancelledInResolve()
    {
        _h.Resolver.Throw = new OperationCanceledException();

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Cancelled, PackageJobStage.Resolve), result);
        Assert.Equal(["ResolveStarted", "ResolveEnded", "Finished"], _h.Reporter.Calls);
    }

    [Fact]
    public async Task ResolverThrows_FinishesFailedAsUnexpected_WithoutStoringTheError()
    {
        var boom = new HttpRequestException("network down");
        _h.Resolver.Throw = boom;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Resolve, Error: boom, Unexpected: true),
            result);
        Assert.False(_h.Downloader.WasCalled);
    }

    [Fact]
    public async Task CancelledWhileResolving_WinsOverTheResolvedUrl()
    {
        using var cts = new CancellationTokenSource();
        _h.Resolver.OnResolve = cts.Cancel;

        var result = await _h.RunAsync(cancellationToken: cts.Token);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Cancelled, PackageJobStage.Resolve), result);
        Assert.False(_h.Downloader.WasCalled);
    }

    [Fact]
    public async Task CancelRequest_IsReportedWhenItHappens_InAnyStage()
    {
        using var cts = new CancellationTokenSource();
        _h.Resolver.OnResolve = cts.Cancel;

        await _h.RunAsync(cancellationToken: cts.Token);

        Assert.Equal(["ResolveStarted", "CancellationRequested", "ResolveEnded", "Finished"], _h.Reporter.Calls);
    }

    // ── Download stage ────────────────────────────────────────────

    [Theory]
    [InlineData(PackageDownloadOutcome.Cancelled, PackageJobOutcome.Cancelled)]
    [InlineData(PackageDownloadOutcome.Failed, PackageJobOutcome.Failed)]
    public async Task DownloadNotCompleted_EndsInDownloadStage_WithoutInstalling(
        PackageDownloadOutcome downloadOutcome, PackageJobOutcome expected)
    {
        _h.Downloader.Outcome = downloadOutcome;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(expected, PackageJobStage.Download), result);
        Assert.False(_h.Installer.WasCalled);
        Assert.Equal("Finished", _h.Reporter.Calls[^1]);
    }

    [Fact]
    public async Task DownloaderThrows_FinishesFailedAsUnexpected()
    {
        var boom = new IOException("disk full");
        _h.Downloader.Throw = boom;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Download, Error: boom, Unexpected: true),
            result);
    }

    [Fact]
    public async Task DownloaderThrowsCancellation_FinishesCancelledInDownload()
    {
        _h.Downloader.Throw = new OperationCanceledException();

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Cancelled, PackageJobStage.Download), result);
    }

    [Fact]
    public async Task DownloadOnly_SkipsInstall()
    {
        var result = await _h.RunAsync(_h.Request with { DownloadOnly = true }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Completed, PackageJobStage.Download), result);
        Assert.False(_h.Installer.WasCalled);
        Assert.DoesNotContain("InstallStarted", _h.Reporter.Calls);
    }

    [Fact]
    public async Task UnpackagedProduct_SkipsInstall()
    {
        var result = await _h.RunAsync(_h.Request with { InstallerType = InstallerType.Unpackaged }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Completed, PackageJobStage.Download), result);
        Assert.False(_h.Installer.WasCalled);
    }

    // ── Install stage ─────────────────────────────────────────────

    [Fact]
    public async Task MissingMainPackage_FailsInInstall_WithoutStoringTheError()
    {
        _h.Downloader.CreateMainFile = false;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Failed, result.Outcome);
        Assert.Equal(PackageJobStage.Install, result.Stage);
        Assert.Equal(PackageDownloadFailure.MissingPackage, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.False(result.Unexpected);
        Assert.False(_h.Installer.WasCalled);
        Assert.Equal(["ResolveStarted", "ResolveEnded", "InstallStarted", "Finished"], _h.Reporter.Calls);
    }

    [Fact]
    public async Task Install_PassesMainPackageDependenciesAndOptions()
    {
        var options = new PackageInstallOptions(InstallDependenciesSeparately: true, InstallPolicy.DeferIfInUse);

        var result = await _h.RunAsync(_h.Request with { Install = options }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered), result);
        Assert.Equal(Path.Combine(_h.WorkDir, Harness.MainFileName), _h.Installer.LastMainPath);
        Assert.Equal([Path.Combine(_h.Downloader.DependenciesDirectory, Harness.DependencyFileName)], _h.Installer.LastDependencies);
        Assert.Equal(options, _h.Installer.LastOptions);
        Assert.Equal(["ResolveStarted", "ResolveEnded", "InstallStarted", "InstallProgress", "InstallProgress", "Finished"], _h.Reporter.Calls);
        Assert.Equal([50, 100], _h.Reporter.InstallProgressValues);
    }

    [Fact]
    public async Task OlderDependency_RemainsOnDisk_OutsideTheCurrentRecord()
    {
        Directory.CreateDirectory(_h.Downloader.DependenciesDirectory);
        var stale = Path.Combine(_h.Downloader.DependenciesDirectory, "Old.Framework_1.0.0.0_x64__8wekyb3d8bbwe.appx");
        File.WriteAllText(stale, "old");
        _h.Records.FileVerified(Harness.ProductId, stale, "hash", isMainPackage: false);

        await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("old", File.ReadAllText(stale));
        Assert.DoesNotContain(stale, _h.Records.PathsOf(Harness.ProductId));
        Assert.DoesNotContain(stale, _h.Installer.LastDependencies);
        Assert.Contains(Path.Combine(_h.Downloader.DependenciesDirectory, Harness.DependencyFileName), _h.Records.PathsOf(Harness.ProductId));
    }

    [Fact]
    public async Task DeferredRegistration_IsReportedOnTheResult()
    {
        _h.Installer.Outcome = InstallOutcome.RegistrationDeferred;

        var result = await _h.RunAsync(_h.Request with { Install = new(Policy: InstallPolicy.DeferIfInUse) }, TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Completed, result.Outcome);
        Assert.True(result.IsRegistrationDeferred);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulDeployment_WithPendingRegistration_ReportsDeferred(bool recordedRetry)
    {
        if (recordedRetry)
            await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        _h.Installer.OnInstall = () => _h.Registration.Pending = true;

        var result = recordedRetry
            ? await _h.InstallDownloadedAsync(_h.Request, TestContext.Current.CancellationToken)
            : await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Completed, result.Outcome);
        Assert.True(result.IsRegistrationDeferred);
    }

    [Fact]
    public async Task CancelAfterDeferredUpdateWasStaged_ReportsPendingRegistration()
    {
        _h.Installer.InstalledVersion = new Version(1, 0, 0, 0);
        _h.Installer.OnInstall = () => _h.Registration.Pending = true;
        _h.Installer.ThrowOnInstall = new OperationCanceledException();

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Completed, result.Outcome);
        Assert.True(result.IsRegistrationDeferred);
    }

    [Theory]
    [InlineData(null, null, PackageJobOutcome.Cancelled)]
    [InlineData(null, "1.0.0.0", PackageJobOutcome.Completed)]
    public async Task InstallCancelled_OfANewApp_IsCompletedOnlyIfItGotInstalled(string? before, string? after, PackageJobOutcome expected)
    {
        _h.Installer.InstalledVersion = before is null ? null : Version.Parse(before);
        _h.Installer.OnInstall = () => _h.Installer.InstalledVersion = after is null ? null : Version.Parse(after);
        _h.Installer.ThrowOnInstall = new OperationCanceledException();

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(PackageJobStage.Install, result.Stage);
    }

    // Bug 2: for an update the old version is always installed, so "any version installed" said Completed.
    [Theory]
    [InlineData("1.0.0.0", PackageJobOutcome.Cancelled)]
    [InlineData("2.0.0.0", PackageJobOutcome.Completed)]
    public async Task InstallCancelled_DuringAnUpdate_IsCompletedOnlyIfTheNewVersionGotInstalled(string after, PackageJobOutcome expected)
    {
        _h.Installer.InstalledVersion = new Version(1, 0, 0, 0);
        _h.Installer.OnInstall = () => _h.Installer.InstalledVersion = Version.Parse(after);
        _h.Installer.ThrowOnInstall = new OperationCanceledException();

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public async Task InstallFailure_IsOnTheResult()
    {
        var boom = new InvalidOperationException("deployment failed");
        _h.Installer.ThrowOnInstall = boom;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Install, Error: boom), result);
    }

    // B8: a download failure's error was written to the record store only, never to the job's result.
    [Fact]
    public async Task DownloadFailure_CarriesTheDownloadersErrorOnTheResult()
    {
        var stalled = new PackageDownloadException(PackageDownloadFailure.Stalled, "The download stalled.");
        _h.Downloader.Outcome = PackageDownloadOutcome.Failed;
        _h.Downloader.Error = stalled;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Download, Error: stalled), result);
    }

    // B8: without a record created beforehand (AddDownload), the download used to fail silently.
    [Fact]
    public async Task AProductWithoutARecord_GetsOneFromTheRequest()
    {
        const string productId = "9NNEW";
        var request = _h.Request with { ProductId = productId, Title = "Northwind", PackageFamilyName = "Northwind_8wekyb3d8bbwe" };

        var result = await _h.RunAsync(request, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        var record = _h.Records.Snapshot(productId);
        Assert.Equal(("Northwind", "Northwind_8wekyb3d8bbwe"), (record.Title, record.PackageFamilyName));
        Assert.Contains(record.Files, f => f.IsMainPackage);
    }

    // ── Install from the downloaded files (retry) ─────────────────

    [Fact]
    public async Task InstallDownloaded_InstallsTheRecordedFiles_WithTheRequestOptions()
    {
        await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        _h.Reporter.Calls.Clear();
        var options = new PackageInstallOptions(ForceUpdateFromAnyVersion: true);

        var result = await _h.InstallDownloadedAsync(_h.Request with { Install = options }, TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered), result);
        Assert.Equal(Path.Combine(_h.WorkDir, Harness.MainFileName), _h.Installer.LastMainPath);
        Assert.Equal([Path.Combine(_h.Downloader.DependenciesDirectory, Harness.DependencyFileName)], _h.Installer.LastDependencies);
        Assert.Equal(options, _h.Installer.LastOptions);
        Assert.Equal(["InstallStarted", "InstallProgress", "InstallProgress", "Finished"], _h.Reporter.Calls);
    }

    [Fact]
    public async Task InstallDownloaded_MissingMainPackage_FailsWithMissingPackage()
    {
        var result = await _h.InstallDownloadedAsync(_h.Request, TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobStage.Install, result.Stage);
        Assert.Equal(PackageDownloadFailure.MissingPackage, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.False(_h.Installer.WasCalled);
        Assert.Equal(["InstallStarted", "Finished"], _h.Reporter.Calls);
    }

    [Fact]
    public async Task InstallDownloaded_DeletedDependency_RequiresRedownloadWithoutInstalling()
    {
        var mainPath = Path.Combine(_h.WorkDir, Harness.MainFileName);
        Directory.CreateDirectory(_h.Downloader.DependenciesDirectory);
        var dependencyPath = Path.Combine(_h.Downloader.DependenciesDirectory, Harness.DependencyFileName);
        var verified = System.Text.Encoding.UTF8.GetBytes("verified payload");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(verified));
        foreach (var path in new[] { mainPath, dependencyPath })
        {
            File.WriteAllBytes(path, verified);
            _h.Records.FileVerified(Harness.ProductId, path, hash, path == mainPath);
        }
        File.Delete(dependencyPath);

        var result = await _h.InstallDownloadedAsync(_h.Request, TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Failed, result.Outcome);
        Assert.Equal(PackageJobStage.Install, result.Stage);
        Assert.Equal(PackageDownloadFailure.MissingPackage, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.False(_h.Installer.WasCalled);
        Assert.False(_h.Resolver.WasCalled);
        Assert.DoesNotContain(dependencyPath, _h.Records.PathsOf(Harness.ProductId));
        Assert.Contains(mainPath, _h.Records.PathsOf(Harness.ProductId));
        Assert.Equal(["InstallStarted", "Finished"], _h.Reporter.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallDownloaded_AlteredRecordedBytes_RequireRedownloadWithoutInstalling(bool mainPackage)
    {
        var mainPath = Path.Combine(_h.WorkDir, Harness.MainFileName);
        Directory.CreateDirectory(_h.Downloader.DependenciesDirectory);
        var dependencyPath = Path.Combine(_h.Downloader.DependenciesDirectory, Harness.DependencyFileName);
        var damagedPath = mainPackage ? mainPath : dependencyPath;
        var verified = System.Text.Encoding.UTF8.GetBytes("verified payload");
        var damaged = System.Text.Encoding.UTF8.GetBytes("truncated");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(verified));
        foreach (var path in new[] { mainPath, dependencyPath })
        {
            File.WriteAllBytes(path, path == damagedPath ? damaged : verified);
            _h.Records.FileVerified(Harness.ProductId, path, hash, path == mainPath);
        }

        var result = await _h.InstallDownloadedAsync(_h.Request, TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Failed, result.Outcome);
        Assert.Equal(PackageJobStage.Download, result.Stage);
        Assert.Equal(PackageDownloadFailure.HashMismatch, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.False(_h.Installer.WasCalled);
        Assert.False(_h.Resolver.WasCalled);
        Assert.DoesNotContain(damagedPath, _h.Records.PathsOf(Harness.ProductId));
    }

    [Fact]
    public async Task InstallDownloaded_Failure_IsOnTheResult()
    {
        await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var boom = new InvalidOperationException("deployment failed");
        _h.Installer.ThrowOnInstall = boom;

        var result = await _h.InstallDownloadedAsync(_h.Request, TestContext.Current.CancellationToken);

        Assert.Equal(new PackageJobResult(PackageJobOutcome.Failed, PackageJobStage.Install, Error: boom), result);
    }

    // ── Faults outside the stage work ─────────────────────────────

    [Theory]
    [InlineData(nameof(IPackageJobReporter.ResolveStarted), PackageJobStage.Resolve)]
    [InlineData(nameof(IPackageJobReporter.InstallStarted), PackageJobStage.Install)]
    public async Task ReporterThrows_StillFinishes_FailedAsUnexpected(string callback, PackageJobStage stage)
    {
        _h.Reporter.ThrowIn = callback;

        var result = await _h.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(PackageJobOutcome.Failed, result.Outcome);
        Assert.Equal(stage, result.Stage);
        Assert.True(result.Unexpected);
        Assert.IsType<InvalidOperationException>(result.Error);
        Assert.Equal("Finished", _h.Reporter.Calls[^1]);
    }
}
