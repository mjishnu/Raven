using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Downloads;
using Raven.Core.Installation;
using Raven.Core.Jobs;
using StoreListings.Library;
using Version = System.Version;

namespace Raven.Tests.Jobs;

internal sealed class FakeResolver : IDownloadUrlResolver
{
    public FileEntry? Entry { get; set; }
    public DownloadUrlFailureReason? Reason { get; set; }
    public Exception? Throw { get; set; }
    public string? ThrowForProduct { get; set; }
    public Action? OnResolve { get; set; }
    public bool WasCalled { get; private set; }
    public string? LastArchRid { get; private set; }
    public PackageVersionTarget? LastVersionTarget { get; private set; }
    public string? LastVersionsArchRid { get; private set; }
    public VersionListResult VersionsResult { get; set; } = new([]);
    public Func<Task<VersionListResult>>? OnGetVersions { get; set; }

    public Task<VersionListResult> GetVersionsAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        string? archRid = null,
        CancellationToken cancellationToken = default
    )
    {
        LastVersionsArchRid = archRid;
        return OnGetVersions?.Invoke() ?? Task.FromResult(VersionsResult);
    }
    public CancellationToken LastToken { get; private set; }
    public bool LastIgnoreDependencyFilter { get; private set; }
    public bool LastFreshStoreData { get; private set; }
    public int Calls { get; private set; }
    public System.Collections.Concurrent.ConcurrentBag<string> Products { get; } = [];

    public Task<DownloadUrlResolution> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        PackageVersionTarget? versionTarget = null,
        bool freshStoreData = false,
        CancellationToken cancellationToken = default
    )
    {
        WasCalled = true;
        Calls++;
        Products.Add(productId);
        LastToken = cancellationToken;
        LastIgnoreDependencyFilter = ignoreDependencyFilter;
        LastFreshStoreData = freshStoreData;
        LastArchRid = archRid;
        LastVersionTarget = versionTarget;
        OnResolve?.Invoke();
        if (productId == ThrowForProduct)
            throw new IOException("Product lookup failed");
        if (Throw is not null)
            throw Throw;
        return Task.FromResult(Reason is { } reason ? DownloadUrlResolution.Fail(reason) : new DownloadUrlResolution(Entry));
    }
}

/// <summary>Writes the main package and dependency files to disk and records them, like the real downloader.</summary>
internal sealed class FakeDownloader(IDownloadRecordStore records, string workDir) : IPackageDownloader
{
    public PackageDownloadOutcome Outcome { get; set; } = PackageDownloadOutcome.Completed;
    public Exception? Error { get; set; }
    public Exception? Throw { get; set; }
    public bool CreateMainFile { get; set; } = true;
    public bool WasCalled { get; private set; }
    public string DependenciesDirectory => Path.Combine(workDir, "Dependencies");

    // Concurrent jobs must not write the same files: the default product keeps the shared layout, others get their own folder.
    private string DirectoryOf(string productId) =>
        productId == Harness.ProductId ? workDir : Path.Combine(workDir, productId);

    public Task<PackageDownloadResult> DownloadAsync(
        FileEntry entry,
        DownloadRecordSnapshot record,
        IPackageJobReporter reporter,
        CancellationToken cancellationToken
    )
    {
        WasCalled = true;
        if (Throw is not null)
            throw Throw;

        var productId = record.ProductId;
        var jobDir = DirectoryOf(productId);
        var depsDir = Path.Combine(jobDir, "Dependencies");
        var mainPath = Path.Combine(jobDir, entry.FileName);
        records.DownloadStarted(
            productId,
            jobDir,
            entry.Dependencies.Select(d => Path.Combine(depsDir, d.FileName)).Append(mainPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

        var depPaths = new List<string>();
        string? mainPackagePath = null;
        if (Outcome == PackageDownloadOutcome.Completed)
        {
            Directory.CreateDirectory(depsDir);
            foreach (var dep in entry.Dependencies)
            {
                var path = Path.Combine(depsDir, dep.FileName);
                File.WriteAllText(path, "dep");
                records.FileVerified(productId, path, "hash", isMainPackage: false);
                depPaths.Add(path);
            }

            if (CreateMainFile)
            {
                File.WriteAllText(mainPath, "main");
                records.FileVerified(productId, mainPath, "hash", isMainPackage: true);
            }
            mainPackagePath = mainPath;
        }

        return Task.FromResult(new PackageDownloadResult(Outcome, jobDir, depsDir, depPaths, mainPackagePath, Error));
    }
}

internal sealed class FakeInstaller : IPackageInstaller
{
    public Exception? ThrowOnInstall { get; set; }
    public Action? OnInstall { get; set; }
    public InstallOutcome Outcome { get; set; } = InstallOutcome.Registered;

    /// <summary>The family's installed version; <see cref="OnInstall"/> can change it to simulate the deployment.</summary>
    public Version? InstalledVersion { get; set; }
    public bool WasCalled { get; private set; }
    public string? LastMainPath { get; private set; }
    public IReadOnlyList<string> LastDependencies { get; private set; } = [];
    public PackageInstallOptions? LastOptions { get; private set; }

    public Task<InstallOutcome> InstallAsync(
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IProgress<int> progress,
        PackageInstallOptions options,
        CancellationToken cancellationToken
    )
    {
        WasCalled = true;
        LastMainPath = mainPackagePath;
        LastDependencies = dependencyPaths;
        LastOptions = options;
        OnInstall?.Invoke();
        progress.Report(50);
        if (ThrowOnInstall is not null)
            throw ThrowOnInstall;
        progress.Report(100);
        return Task.FromResult(Outcome);
    }

    public Task<Version?> GetInstalledVersionAsync(string? packageFamilyName, CancellationToken cancellationToken) =>
        Task.FromResult(InstalledVersion);
}

internal sealed class MemoryRecordStore : IDownloadRecordStore
{
    private sealed class Record
    {
        public required string Title { get; init; }
        public required InstallerType InstallerType { get; init; }
        public string? PackageFamilyName { get; init; }
        public List<DownloadedFileInfo> Files { get; } = [];
        public string? DownloadPath { get; set; }
    }

    // Concurrent jobs add records for different products; each product's record is touched by one job at a time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Record> _records = [];

    public void Add(string productId, string title, InstallerType installerType, string? pfn) =>
        _records[productId] = new Record { Title = title, InstallerType = installerType, PackageFamilyName = pfn };

    public bool Contains(string productId) => _records.ContainsKey(productId);

    public DownloadRecordSnapshot Snapshot(string productId)
    {
        var r = _records[productId];
        return new DownloadRecordSnapshot(productId, r.Title, r.InstallerType, r.PackageFamilyName, r.Files.ToList());
    }

    public IReadOnlyList<string> PathsOf(string productId) => _records[productId].Files.Select(f => f.Path).ToList();

    public string? DownloadPathOf(string productId) => _records[productId].DownloadPath;

    public DownloadRecordSnapshot EnsureRecord(string productId, string title, InstallerType installerType, string? packageFamilyName)
    {
        if (!_records.ContainsKey(productId))
            Add(productId, title, installerType, packageFamilyName);
        return Snapshot(productId);
    }

    public string? GetFileHash(string productId, string filePath) =>
        _records[productId].Files.FirstOrDefault(f => PathEquals(f.Path, filePath))?.Hash;

    public void DownloadStarted(string productId, string downloadPath, IReadOnlySet<string> expectedPaths)
    {
        _records[productId].DownloadPath = downloadPath;
        _records[productId].Files.RemoveAll(f => !expectedPaths.Contains(f.Path));
    }

    public void ForgetFile(string productId, string filePath) =>
        _records[productId].Files.RemoveAll(f => PathEquals(f.Path, filePath));

    public void FileVerified(string productId, string filePath, string? hash, bool isMainPackage)
    {
        ForgetFile(productId, filePath);
        _records[productId].Files.Add(new DownloadedFileInfo(filePath, hash, isMainPackage));
    }

    private static bool PathEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

internal sealed class RecordingReporter : IPackageJobReporter
{
    public List<string> Calls { get; } = [];
    public List<int> InstallProgressValues { get; } = [];
    public PackageJobResult? Result { get; private set; }

    /// <summary>The callback (by name) that throws, to simulate a faulty reporter.</summary>
    public string? ThrowIn { get; set; }

    public void ResolveStarted() => Record(nameof(ResolveStarted));
    public void ResolveEnded() => Record(nameof(ResolveEnded));
    public void DownloadStarted(int fileCount) => Record(nameof(DownloadStarted));
    public void FileStarted(int fileIndex, int fileCount) => Record(nameof(FileStarted));
    public void DownloadProgress(int percent, long receivedBytes, long totalBytes) => Record(nameof(DownloadProgress));
    public List<int> RetryAttempts { get; } = [];
    public void RetryScheduled(int attempt, int maxAttempts)
    {
        RetryAttempts.Add(attempt);
        Record(nameof(RetryScheduled));
    }
    public void Stalled() => Record(nameof(Stalled));
    public void CancellationRequested() => Record(nameof(CancellationRequested));
    public void DownloadCompleted() => Record(nameof(DownloadCompleted));
    public void InstallStarted() => Record(nameof(InstallStarted));

    public void InstallProgress(int percent)
    {
        Record(nameof(InstallProgress));
        InstallProgressValues.Add(percent);
    }

    public void Finished(PackageJobResult result)
    {
        Calls.Add(nameof(Finished));
        Result = result;
    }

    private void Record(string call)
    {
        Calls.Add(call);
        if (call == ThrowIn)
            throw new InvalidOperationException($"{call} failed");
    }
}

/// <summary>A runner wired to fakes, with one packaged product ("9NTEST") already recorded.</summary>
internal sealed class Harness : IDisposable
{
    public const string ProductId = "9NTEST";
    public const string MainFileName = "Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe.msix";
    public const string DependencyFileName = "Microsoft.VCLibs.140.00_14.0.0.0_x64__8wekyb3d8bbwe.appx";

    public string WorkDir { get; } = Path.Combine(Path.GetTempPath(), "raven-job-tests-" + Guid.NewGuid().ToString("N"));
    public FakeRegistration Registration { get; } = new();
    public FakeResolver Resolver { get; } = new();
    public FakeInstaller Installer { get; } = new();
    public MemoryRecordStore Records { get; } = new();
    public RecordingReporter Reporter { get; } = new();
    public FakeDownloader Downloader { get; }
    public PackageJobRequest Request { get; } = new(ProductId, InstallerType.Packaged, Market.US, Lang.en);

    public Harness()
    {
        Directory.CreateDirectory(WorkDir);
        Downloader = new FakeDownloader(Records, WorkDir);
        Records.Add(ProductId, "Contoso App", InstallerType.Packaged, "Contoso.App_8wekyb3d8bbwe");
        Resolver.Entry = new FileEntry(
            MainFileName,
            "https://example.invalid/main",
            [new FileEntry(DependencyFileName, "https://example.invalid/dep", [])]
        );
    }

    public PackageJobRunner Runner => new(Resolver, Downloader, Installer, Records, NullLogger<PackageJobRunner>.Instance, Registration);

    public Task<PackageJobResult> RunAsync(PackageJobRequest? request = null, CancellationToken cancellationToken = default) =>
        Runner.RunAsync(request ?? Request, Reporter, cancellationToken);

    public Task<PackageJobResult> InstallDownloadedAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
        Runner.InstallDownloadedAsync(request, Reporter, cancellationToken);

    public void Dispose()
    {
        if (Directory.Exists(WorkDir))
            Directory.Delete(WorkDir, recursive: true);
    }
}

internal sealed class FakeRegistration : Raven.Core.Packages.IPackageRegistrationState
{
    public bool Pending { get; set; }
    public bool IsRegistrationPending(string packageFamilyName) => Pending;
}
