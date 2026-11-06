using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Core.Downloads;
using Raven.Tests.Jobs;
using StoreListings.Library;

namespace Raven.Tests.Downloads;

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
    private readonly ListLogger<FileFetcher> _logger = new();

    private string AppDir => Path.Combine(_root, Title + " (" + ProductId + ")");
    private string PackageDir => Path.Combine(AppDir, Path.GetFileNameWithoutExtension(MainName));
    private string DepsDir => Path.Combine(PackageDir, "Dependencies");
    private string MainPath => Path.Combine(PackageDir, MainName);
    private string DepPath => Path.Combine(DepsDir, DepName);

    public PackageDownloaderTests() => _records.Add(ProductId, Title, InstallerType.Packaged, "Contoso.App_8wekyb3d8bbwe");

    public void Dispose()
    {
        _server.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private PackageDownloader CreateDownloader(int maxRetries = 2, int stallTimeoutMs = 10_000, int maxBackoffMs = 10)
    {
        var options = Options.Create(new PackageDownloaderOptions
        {
            DownloadsRoot = _root,
            MaxRetriesPerFile = maxRetries,
            StallTimeout = TimeSpan.FromMilliseconds(stallTimeoutMs),
            MaxBackoff = TimeSpan.FromMilliseconds(maxBackoffMs),
        });
        return new(_records, new DownloadPlanner(_records, options), new FileFetcher(options, _logger, TimeProvider.System));
    }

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
        Assert.Equal(PackageDir, result.DownloadDirectory);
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

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(410)]
    public async Task PermanentHttpErrors_FailOnTheFirstRequest(int status)
    {
        _server.Respond = _ => (status, []);
        var result = await CreateDownloader(maxRetries: 3).DownloadAsync(
            new FileEntry(MainName, _server.Url("pkg"), []), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Equal((System.Net.HttpStatusCode)status, Assert.IsType<HttpStatusException>(result.Error).StatusCode);
        Assert.Equal(1, _server.RequestCount);
        Assert.Empty(_reporter.RetryAttempts);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task TransientHttpErrors_ReportTheNextAttemptOnce(int status)
    {
        var calls = 0;
        _server.Respond = _ => ++calls == 1 ? (status, []) : (200, Encoding.UTF8.GetBytes("package"));
        var result = await CreateDownloader(maxRetries: 2).DownloadAsync(
            new FileEntry(MainName, _server.Url("pkg"), []), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(2, _server.RequestCount);
        Assert.Equal([2], _reporter.RetryAttempts);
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

    // ---- Safety net for C1 (one HttpClient engine): cancel, retries, Retry-After, ranges, hash reuse ----

    [Fact]
    public async Task ACancelMidDownload_ReturnsCancelledQuickly_WithoutAHash()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.StallMidBody = true;
        _server.Respond = _ => (200, new byte[100_000]);
        using var cts = new CancellationTokenSource();
        var download = CreateDownloader(stallTimeoutMs: 60_000).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, cts.Token);

        while (_server.RequestCount == 0)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken); // the first half of the body is on its way
        await cts.CancelAsync();

        var result = await download.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Cancelled, result.Outcome);
        Assert.DoesNotContain("Stalled", _reporter.Calls);
        Assert.DoesNotContain("DownloadCompleted", _reporter.Calls);
        Assert.Null(_records.GetFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task ADownloadThatDropsOnce_IsRetried_AndThenSucceeds()
    {
        SeedOnDisk(DepPath, "dep-digest");
        var body = Encoding.UTF8.GetBytes(new string('x', 100_000));
        var calls = 0;
        _server.Respond = _ =>
        {
            _server.CloseMidBody = calls++ == 0; // only the first request is cut short
            return (200, body);
        };

        var result = await CreateDownloader(maxRetries: 3).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep, mainDigest: Sha1Base64(body)), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(body, File.ReadAllBytes(MainPath));
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.Equal(Sha1Base64(body), _records.GetFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task AServerErrorWithRetryAfter_WaitsThatLong_ThenSucceeds()
    {
        SeedOnDisk(DepPath, "dep-digest");
        var calls = 0;
        _server.RetryAfter = "1";
        _server.Respond = _ => calls++ == 0 ? (503, []) : (200, Encoding.UTF8.GetBytes("the package"));

        // Without the header the first wait would be 1000 ms plus up to 500 ms of jitter.
        var result = await CreateDownloader(maxRetries: 2, maxBackoffMs: 5_000).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("retrying in 1000 ms"));
    }

    [Fact]
    public async Task AFullDownload_AsksForNoRanges_EvenWhenTheServerOffersThem()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.HonorRanges = true;
        _server.Respond = _ => (200, new byte[50_000]);

        var result = await CreateDownloader().DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep, mainDigest: null), _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.All(_server.Requests, r => Assert.Null(r.Range));
        Assert.Equal(new byte[50_000], File.ReadAllBytes(MainPath));
    }

    [Fact]
    public async Task AFileDownloadedAndVerified_IsReusedOnTheNextRun()
    {
        SeedOnDisk(DepPath, "dep-digest");
        var body = Encoding.UTF8.GetBytes("the real package");
        _server.Respond = _ => (200, body);
        var entry = Entry(_server.Url("main"), UnreachableDep, mainDigest: Sha1Base64(body));
        var downloader = CreateDownloader();

        await downloader.DownloadAsync(entry, _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);
        var requestsAfterFirstRun = _server.RequestCount;
        var second = await downloader.DownloadAsync(entry, _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, second.Outcome);
        Assert.Equal(requestsAfterFirstRun, _server.RequestCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APreviouslyVerifiedFileWhoseBytesChanged_IsDownloadedAgain(bool mainPackage)
    {
        var mainBody = Encoding.UTF8.GetBytes("the real main package");
        var depBody = Encoding.UTF8.GetBytes("the real dependency");
        var mainHash = Sha1Base64(mainBody);
        var depHash = Sha1Base64(depBody);
        Directory.CreateDirectory(DepsDir);
        var damaged = Encoding.UTF8.GetBytes("truncated");
        File.WriteAllBytes(MainPath, mainPackage ? damaged : mainBody);
        File.WriteAllBytes(DepPath, mainPackage ? depBody : damaged);
        // The saved digests describe the original download, before these current bytes changed.
        _records.FileVerified(ProductId, MainPath, mainHash, isMainPackage: true);
        _records.FileVerified(ProductId, DepPath, depHash, isMainPackage: false);
        var damagedPath = mainPackage ? MainPath : DepPath;
        _server.Respond = path => (200, path == "main" ? mainBody : depBody);

        var result = await CreateDownloader().DownloadAsync(
            Entry(_server.Url("main"), _server.Url("dep"), mainHash, depHash),
            _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(mainPackage ? mainBody : depBody, File.ReadAllBytes(damagedPath));
        Assert.Equal(1, _server.RequestCount);
        Assert.Equal(mainPackage ? mainHash : depHash, _records.GetFileHash(ProductId, damagedPath));
    }

    [Fact]
    public async Task AStaleFileWithABlockmap_IsPatchedWithRangeRequestsOnly()
    {
        const int blockSize = 4096;
        SeedOnDisk(DepPath, "dep-digest");
        var remote = new byte[10 * blockSize];
        new Random(7).NextBytes(remote);
        var stale = remote.ToArray();
        stale[3 * blockSize + 17] ^= 0xFF; // block 3 differs
        Directory.CreateDirectory(PackageDir);
        await File.WriteAllBytesAsync(MainPath, stale, TestContext.Current.CancellationToken);
        _records.FileVerified(ProductId, MainPath, "an-older-digest", isMainPackage: true);

        var cab = MakeBlockMapCab(remote, blockSize);
        _server.HonorRanges = true;
        _server.Respond = path => path switch
        {
            "pkg" => (200, remote),
            "map.cab" => (200, cab),
            _ => (404, []),
        };
        var entry = new FileEntry(MainName, _server.Url("pkg"), [new FileEntry(DepName, UnreachableDep, [], Digest: "dep-digest")],
            Digest: Sha1Base64(remote), BlockmapUrl: _server.Url("map.cab"), BlockmapCabFileDigest: Sha1Base64(cab));

        var result = await CreateDownloader().DownloadAsync(entry, _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(remote, File.ReadAllBytes(MainPath));
        Assert.Equal(Sha1Base64(remote), _records.GetFileHash(ProductId, MainPath));
        var packageGets = _server.Requests.Where(r => r.Method == "GET" && r.Path == "pkg").ToList();
        var range = Assert.Single(packageGets);
        Assert.Equal($"{3 * blockSize}-{4 * blockSize - 1}", range.Range);
        Assert.True(Directory.Exists(Path.Combine(PackageDir, ".blockmaps")));
    }

    [Fact]
    public async Task FreshFileWithBlockmap_DoesNotRequestTheCab()
    {
        var body = Encoding.UTF8.GetBytes("fresh package");
        _server.Respond = path => path == "pkg" ? (200, body) : (404, []);
        var entry = new FileEntry(MainName, _server.Url("pkg"), [], Digest: Sha1Base64(body),
            BlockmapUrl: _server.Url("map.cab"), BlockmapCabFileDigest: "digest");
        var result = await CreateDownloader(maxRetries: 1).DownloadAsync(entry, _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.DoesNotContain(_server.Requests, r => r.Path == "map.cab");
        Assert.Equal(body, File.ReadAllBytes(MainPath));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("cab")]
    [InlineData("xml")]
    public async Task BlockmapFailure_FallsBackWithinTheSameAttempt(string failure)
    {
        SeedOnDisk(MainPath, "old");
        var body = Encoding.UTF8.GetBytes("full package");
        var cab = failure == "xml" ? MakeBlockMapCab(body, 4096, "<invalid>") : Encoding.UTF8.GetBytes("invalid cab");
        _server.Respond = path => path == "pkg" ? (200, body) : (failure == "http" ? 404 : 200, cab);
        var entry = new FileEntry(MainName, _server.Url("pkg"), [], Digest: Sha1Base64(body),
            BlockmapUrl: _server.Url("map.cab"), BlockmapCabFileDigest: Sha1Base64(cab));
        var result = await CreateDownloader(maxRetries: 1).DownloadAsync(entry, _records.Snapshot(ProductId), _reporter, TestContext.Current.CancellationToken);
        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(body, File.ReadAllBytes(MainPath));
        Assert.DoesNotContain("RetryScheduled", _reporter.Calls);
    }

    private static byte[] MakeBlockMapCab(byte[] remote, int blockSize, string? xmlOverride = null)
    {
        XNamespace ns = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable";
        var blocks = remote.Chunk(blockSize).Select(b => new XElement(ns + "Block", new XAttribute("Hash", Convert.ToBase64String(SHA256.HashData(b)))));
        var xml = new XDocument(new XElement(ns + "BlockMap", new XElement(ns + "AppxBlockTable", new XAttribute("BlockSize", blockSize), blocks)));

        var dir = Directory.CreateTempSubdirectory("raven-makecab-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "BlockMap.xml"), xmlOverride ?? xml.ToString());
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"), "BlockMap.xml blockmap.cab")
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var process = Process.Start(psi)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            return File.ReadAllBytes(Path.Combine(dir, "blockmap.cab"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
