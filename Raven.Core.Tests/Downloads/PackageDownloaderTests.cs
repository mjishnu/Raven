using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Core.Downloads;
using Raven.Core.Tests.Jobs;
using StoreListings.Library;

namespace Raven.Core.Tests.Downloads;

public sealed class PackageDownloaderTests : IDisposable
{
    private const string ProductId = "9NTEST";
    private const string Title = "Contoso App";
    private const string MainName = "Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe.msix";
    private const string DepName = "Microsoft.VCLibs.140.00_14.0.0.0_x64__8wekyb3d8bbwe.appx";
    // Port 9 (discard) is closed; these URLs must never be contacted. They differ because the
    // downloader de-duplicates files by URL.
    private const string UnreachableMain = "http://127.0.0.1:9/main";
    private const string UnreachableDep = "http://127.0.0.1:9/dep";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-dl-tests-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryRecordStore _records = new();
    private readonly RecordingReporter _reporter = new();
    private readonly LocalHttpServer _server = new();
    private readonly ListLogger<PackageDownloader> _logger = new();

    private string AppDir => Path.Combine(_root, Title);
    private string DepsDir => Path.Combine(AppDir, "Dependencies");
    private string MainPath => Path.Combine(AppDir, MainName);
    private string DepPath => Path.Combine(DepsDir, DepName);

    public PackageDownloaderTests() => _records.Add(ProductId, Title, InstallerType.Packaged, "Contoso.App_8wekyb3d8bbwe");

    public void Dispose()
    {
        _server.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private PackageDownloader CreateDownloader(int maxRetries = 2, int stallTimeoutMs = 10_000) =>
        new(_records, Options.Create(new PackageDownloaderOptions
        {
            DownloadsRoot = _root,
            MaxRetriesPerFile = maxRetries,
            StallTimeout = TimeSpan.FromMilliseconds(stallTimeoutMs),
            MaxBackoff = TimeSpan.FromMilliseconds(10),
        }), _logger, TimeProvider.System);

    private static FileEntry Entry(string mainUrl, string depUrl, string? mainDigest = "main-digest", string? depDigest = "dep-digest") =>
        new(MainName, mainUrl, [new FileEntry(DepName, depUrl, [], Digest: depDigest)], Digest: mainDigest);

    private void SeedOnDisk(string path, string? storedHash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "cached");
        _records.FileVerified(ProductId, path, storedHash, isMainPackage: path == MainPath);
    }

    [Fact]
    public async Task VerifiedFilesOnDisk_AreReusedWithoutDownloading()
    {
        SeedOnDisk(MainPath, "main-digest");
        SeedOnDisk(DepPath, "dep-digest");

        var result = await CreateDownloader().DownloadAsync(Entry(UnreachableMain, UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(AppDir, result.DownloadDirectory);
        Assert.Equal(DepsDir, result.DependenciesDirectory);
        Assert.Equal([DepPath], result.CurrentDependencyPaths);
        Assert.Equal(0, _server.RequestCount);
        Assert.Equal(["DownloadStarted", "FileStarted", "FileStarted", "DownloadCompleted"], _reporter.Calls);
        Assert.Equal("main-digest", _records.GetFileHash(ProductId, MainPath));
        Assert.Equal(MainPath, result.MainPackagePath);
        Assert.Equal(AppDir, _records.DownloadPathOf(ProductId));
    }

    [Fact]
    public async Task PreCancelledToken_ReturnsCancelled()
    {
        var result = await CreateDownloader().DownloadAsync(
            Entry(UnreachableMain, UnreachableDep), _records.Snapshot(ProductId), _reporter, new CancellationToken(canceled: true));

        Assert.Equal(PackageDownloadOutcome.Cancelled, result.Outcome);
        Assert.DoesNotContain("DownloadCompleted", _reporter.Calls);
    }

    [Fact]
    public async Task RecordEntriesForOtherFiles_AreRemoved()
    {
        SeedOnDisk(MainPath, "main-digest");
        SeedOnDisk(DepPath, "dep-digest");
        var obsolete = Path.Combine(DepsDir, "Old.Framework_1.0.0.0_x64__8wekyb3d8bbwe.appx");
        _records.FileVerified(ProductId, obsolete, "old", isMainPackage: false);

        await CreateDownloader().DownloadAsync(Entry(UnreachableMain, UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(obsolete, _records.PathsOf(ProductId));
    }

    [Fact]
    public async Task MissingFiles_AreDownloaded_AndHashesStoredAfterwards()
    {
        var mainBody = Encoding.UTF8.GetBytes(new string('m', 200_000));
        var depBody = Encoding.UTF8.GetBytes("dependency bytes");
        _server.Respond = path => path switch
        {
            "main" => (200, mainBody),
            "dep" => (200, depBody),
            _ => (404, []),
        };

        var result = await CreateDownloader().DownloadAsync(
            Entry(_server.Url("main"), _server.Url("dep")), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(mainBody, File.ReadAllBytes(MainPath));
        Assert.Equal(depBody, File.ReadAllBytes(DepPath));
        Assert.Equal("main-digest", _records.GetFileHash(ProductId, MainPath));
        Assert.Equal("dep-digest", _records.GetFileHash(ProductId, DepPath));
        Assert.Equal([DepPath], result.CurrentDependencyPaths);
        Assert.Contains("DownloadProgress", _reporter.Calls);
        Assert.Equal("DownloadCompleted", _reporter.Calls[^1]);
    }

    [Fact]
    public async Task StaleLocalFile_IsDownloadedAgain()
    {
        SeedOnDisk(DepPath, "dep-digest");
        SeedOnDisk(MainPath, "an-older-digest");
        var mainBody = Encoding.UTF8.GetBytes("new main");
        _server.Respond = path => path == "main" ? (200, mainBody) : (404, []);

        var result = await CreateDownloader().DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(mainBody, File.ReadAllBytes(MainPath));
        Assert.Equal("main-digest", _records.GetFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task ServerErrors_AreRetried_ThenFailWithTheErrorStored()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.Respond = _ => (500, []);

        var result = await CreateDownloader(maxRetries: 2).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.DoesNotContain("DownloadCompleted", _reporter.Calls);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is not null && e.Message.Contains("retrying"));
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("failed after 2 attempts"));
        Assert.NotNull(result.Error);
        Assert.Null(_records.GetFileHash(ProductId, MainPath));
    }

    private static string Sha1Base64(byte[] body) => Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(body));

    [Fact]
    public async Task ADownloadMatchingItsPublishedSha1_IsStoredWithThatHash()
    {
        SeedOnDisk(DepPath, "dep-digest");
        var body = Encoding.UTF8.GetBytes("the real package");
        _server.Respond = _ => (200, body);

        var result = await CreateDownloader().DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep, mainDigest: Sha1Base64(body)), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(Sha1Base64(body), _records.GetFileHash(ProductId, MainPath));
    }

    // Bug 16: the expected digest was recorded without hashing the file, so a bad file was reused forever.
    [Fact]
    public async Task ADownloadNotMatchingItsPublishedSha1_IsRetried_AndFailsWithoutAHash()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.Respond = _ => (200, Encoding.UTF8.GetBytes("a corrupted package"));

        var result = await CreateDownloader(maxRetries: 2).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep, mainDigest: Sha1Base64(Encoding.UTF8.GetBytes("the real package"))),
            _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.Equal(PackageDownloadFailure.HashMismatch, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.Null(_records.GetFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task AnInstaller_IsCheckedAgainstItsSha256()
    {
        _records.Add("9NUNPKG", "Fabrikam Setup", InstallerType.Unpackaged, null);
        _server.Respond = _ => (200, Encoding.UTF8.GetBytes("a corrupted installer"));
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("the installer")));

        var result = await CreateDownloader(maxRetries: 1).DownloadAsync(
            new FileEntry("setup.exe", _server.Url("setup"), [], Sha256: expected), _records.Snapshot("9NUNPKG"), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Equal(PackageDownloadFailure.HashMismatch, Assert.IsType<PackageDownloadException>(result.Error).Failure);
    }

    // Bug 17: the library retried mid-stream errors itself, indefinitely, so they surfaced only as a stall.
    [Fact]
    public async Task AConnectionDroppedMidBody_FailsWithTheRealError_NotAsAStall()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.CloseMidBody = true;
        _server.HonorRanges = true;
        _server.Respond = _ => (200, new byte[200_000]);

        var result = await CreateDownloader(maxRetries: 2, stallTimeoutMs: 5_000).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.DoesNotContain("Stalled", _reporter.Calls);
        Assert.IsNotType<PackageDownloadException>(result.Error);
        Assert.InRange(_server.RequestCount, 2, 4); // our two attempts, at most two requests each
    }

    [Fact]
    public async Task StalledDownload_IsRetried_ThenFailsAsStalled_WithoutAHash()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.StallMidBody = true;
        _server.Respond = _ => (200, new byte[100_000]);
        var downloader = CreateDownloader(maxRetries: 2, stallTimeoutMs: 500);

        var result = await downloader.DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Contains("Stalled", _reporter.Calls);
        Assert.Contains(_logger.Entries, e => e.Message.Contains("stalled on attempt"));
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.Equal(PackageDownloadFailure.Stalled, Assert.IsType<PackageDownloadException>(result.Error).Failure);
        Assert.Null(_records.GetFileHash(ProductId, MainPath));
    }
}
