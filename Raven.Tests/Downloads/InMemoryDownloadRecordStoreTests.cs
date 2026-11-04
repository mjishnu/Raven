using StoreListings.Library;

namespace Raven.Tests.Downloads;

public class InMemoryDownloadRecordStoreTests
{
    private const string ProductId = "9NTEST";
    private const string MainFile = @"C:\downloads\Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe.msix";
    private const string DependencyFile = @"C:\downloads\Microsoft.VCLibs.140.00_14.0.0.0_x64__8wekyb3d8bbwe.appx";

    private readonly InMemoryDownloadRecordStore _store = new();

    [Fact]
    public void EnsureRecord_CreatesOnce_AndKeepsTheFirstDetails()
    {
        var first = _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, "Contoso.App_8wekyb3d8bbwe");
        _store.FileVerified(ProductId, MainFile, "hash", isMainPackage: true);

        var second = _store.EnsureRecord(ProductId, "Other title", InstallerType.Unpackaged, null);

        Assert.Equal(ProductId, first.ProductId);
        Assert.Empty(first.Files);
        Assert.Equal("Contoso App", second.Title);
        Assert.Equal(InstallerType.Packaged, second.InstallerType);
        Assert.Equal("Contoso.App_8wekyb3d8bbwe", second.PackageFamilyName);
        Assert.Single(second.Files);
    }

    [Fact]
    public void FileVerified_IsReturnedByHashAndSnapshot()
    {
        _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null);

        _store.FileVerified(ProductId, MainFile, "main-hash", isMainPackage: true);
        _store.FileVerified(ProductId, DependencyFile, null, isMainPackage: false);

        Assert.Equal("main-hash", _store.GetFileHash(ProductId, MainFile.ToUpperInvariant()));
        Assert.Null(_store.GetFileHash(ProductId, DependencyFile));
        var files = _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null).Files;
        Assert.Equal(
            [new DownloadedFileInfo(MainFile, "main-hash", true), new DownloadedFileInfo(DependencyFile, null, false)],
            files);
    }

    [Fact]
    public void FileVerified_ForAKnownFile_ReplacesItsHash()
    {
        _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null);
        _store.FileVerified(ProductId, MainFile, "old", isMainPackage: false);

        _store.FileVerified(ProductId, MainFile.ToUpperInvariant(), "new", isMainPackage: true);

        var file = Assert.Single(_store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null).Files);
        Assert.Equal("new", file.Hash);
        Assert.True(file.IsMainPackage);
    }

    [Fact]
    public void DownloadStarted_DropsFilesThatAreNotExpected()
    {
        _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null);
        _store.FileVerified(ProductId, MainFile, "main-hash", isMainPackage: true);
        _store.FileVerified(ProductId, DependencyFile, "dependency-hash", isMainPackage: false);

        _store.DownloadStarted(ProductId, @"C:\downloads", new HashSet<string> { MainFile });

        var file = Assert.Single(_store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null).Files);
        Assert.Equal(MainFile, file.Path);
        Assert.Null(_store.GetFileHash(ProductId, DependencyFile));
    }

    [Fact]
    public void ForgetFile_RemovesTheFileAndItsHash()
    {
        _store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null);
        _store.FileVerified(ProductId, MainFile, "main-hash", isMainPackage: true);

        _store.ForgetFile(ProductId, MainFile.ToUpperInvariant());

        Assert.Null(_store.GetFileHash(ProductId, MainFile));
        Assert.Empty(_store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null).Files);
    }

    [Fact]
    public void AProductWithoutARecord_HasNoHash_AndIgnoresTheOtherCalls()
    {
        Assert.Null(_store.GetFileHash(ProductId, MainFile));

        _store.FileVerified(ProductId, MainFile, "hash", isMainPackage: true);
        _store.DownloadStarted(ProductId, @"C:\downloads", new HashSet<string>());
        _store.ForgetFile(ProductId, MainFile);

        Assert.Null(_store.GetFileHash(ProductId, MainFile));
        Assert.Empty(_store.EnsureRecord(ProductId, "Contoso App", InstallerType.Packaged, null).Files);
    }
}
