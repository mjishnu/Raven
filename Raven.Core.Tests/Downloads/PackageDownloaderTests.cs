using System.Text;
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

    private PackageDownloader CreateDownloader(int maxRetries = 2) =>
        new(_records, _root, maxRetriesPerFile: maxRetries, noProgressTimeoutMs: 10_000, maxBackoffMs: 10);

    private static FileEntry Entry(string mainUrl, string depUrl, string? mainDigest = "main-digest", string? depDigest = "dep-digest") =>
        new(MainName, mainUrl, [new FileEntry(DepName, depUrl, [], Digest: depDigest)], Digest: mainDigest);

    private void SeedOnDisk(string path, string? storedHash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "cached");
        _records.AddDownloadedFile(ProductId, path, storedHash, isMainPackage: path == MainPath);
    }

    [Fact]
    public async Task VerifiedFilesOnDisk_AreReusedWithoutDownloading()
    {
        SeedOnDisk(MainPath, "main-digest");
        SeedOnDisk(DepPath, "dep-digest");

        var result = await CreateDownloader().DownloadAsync(Entry(UnreachableMain, UnreachableDep), ProductId, _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(AppDir, result.DownloadDirectory);
        Assert.Equal(DepsDir, result.DependenciesDirectory);
        Assert.Equal([DepPath], result.CurrentDependencyPaths);
        Assert.Equal(0, _server.RequestCount);
        Assert.Equal(["DownloadStarted", "FileStarted", "FileStarted", "DownloadCompleted"], _reporter.Calls);
        Assert.Equal("main-digest", _records.GetDownloadedFileHash(ProductId, MainPath));
        Assert.Equal(1, _records.FlushCount);
    }

    [Fact]
    public async Task PreCancelledToken_ReturnsCancelled()
    {
        var result = await CreateDownloader().DownloadAsync(
            Entry(UnreachableMain, UnreachableDep), ProductId, _reporter, new CancellationToken(canceled: true));

        Assert.Equal(PackageDownloadOutcome.Cancelled, result.Outcome);
        Assert.DoesNotContain("DownloadCompleted", _reporter.Calls);
    }

    [Fact]
    public async Task UnknownProduct_Fails()
    {
        var result = await CreateDownloader().DownloadAsync(
            Entry(UnreachableMain, UnreachableDep), "UNKNOWN", _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task RecordEntriesForOtherFiles_AreRemoved()
    {
        SeedOnDisk(MainPath, "main-digest");
        SeedOnDisk(DepPath, "dep-digest");
        var obsolete = Path.Combine(DepsDir, "Old.Framework_1.0.0.0_x64__8wekyb3d8bbwe.appx");
        _records.AddDownloadedFile(ProductId, obsolete, "old", isMainPackage: false);

        await CreateDownloader().DownloadAsync(Entry(UnreachableMain, UnreachableDep), ProductId, _reporter, TestContext.Current.CancellationToken);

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
            Entry(_server.Url("main"), _server.Url("dep")), ProductId, _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(mainBody, File.ReadAllBytes(MainPath));
        Assert.Equal(depBody, File.ReadAllBytes(DepPath));
        Assert.Equal("main-digest", _records.GetDownloadedFileHash(ProductId, MainPath));
        Assert.Equal("dep-digest", _records.GetDownloadedFileHash(ProductId, DepPath));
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
            Entry(_server.Url("main"), UnreachableDep), ProductId, _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Completed, result.Outcome);
        Assert.Equal(mainBody, File.ReadAllBytes(MainPath));
        Assert.Equal("main-digest", _records.GetDownloadedFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task ServerErrors_AreRetried_ThenFailWithTheErrorStored()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.Respond = _ => (500, []);

        var result = await CreateDownloader(maxRetries: 2).DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), ProductId, _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.DoesNotContain("DownloadCompleted", _reporter.Calls);
        Assert.NotNull(_records.ErrorOf(ProductId));
        Assert.Null(_records.GetDownloadedFileHash(ProductId, MainPath));
    }

    [Fact]
    public async Task StalledDownload_IsRetried_ThenFailsAsStalled_WithoutAHash()
    {
        SeedOnDisk(DepPath, "dep-digest");
        _server.StallMidBody = true;
        _server.Respond = _ => (200, new byte[100_000]);
        var downloader = new PackageDownloader(_records, _root, maxRetriesPerFile: 2, noProgressTimeoutMs: 500, maxBackoffMs: 10);

        var result = await downloader.DownloadAsync(
            Entry(_server.Url("main"), UnreachableDep), ProductId, _reporter, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDownloadOutcome.Failed, result.Outcome);
        Assert.Contains("Stalled", _reporter.Calls);
        Assert.Contains("RetryScheduled", _reporter.Calls);
        Assert.Equal(PackageDownloadFailure.Stalled, Assert.IsType<PackageDownloadException>(_records.ErrorOf(ProductId)).Failure);
        Assert.Null(_records.GetDownloadedFileHash(ProductId, MainPath));
    }
}
