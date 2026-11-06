using System.IO.Compression;
using System.Security.Cryptography;
using Raven.Updater;

namespace Raven.Tests.Updates;

public sealed class VerifiedUpdatePayloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("raven-verified-payload-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void VerifiedArchiveStreamsFilesWithoutExtractingThem()
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe", "assets/data.bin", SelfUpdateFiles.ManifestName);
        using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles());

        Assert.Equal(4, payload.Files.Count);
        Assert.Contains(Path.Combine("assets", "data.bin"), payload.Files);
        using var stream = payload.OpenRead("rAvEn.ExE");
        using var reader = new StreamReader(stream);
        Assert.Equal("payload:Raven.exe", reader.ReadToEnd());
        Assert.Equal([archive], Directory.GetFileSystemEntries(_root));
        Assert.Throws<FileNotFoundException>(() => payload.OpenRead("../Raven.exe"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sha1:0123456789012345678901234567890123456789")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    public void WrongOrUnsupportedDigestRejectsArchive(string digest)
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe");
        Assert.Throws<InvalidDataException>(() => { using var payload = ZipUpdatePayload.Open(archive, digest, new SelfUpdateFiles()); });
        using var writable = new FileStream(archive, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Fact]
    public void ArchiveCannotBeWrittenDeletedOrReplacedWhilePayloadIsOpen()
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe");
        using (var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles()))
        {
            Assert.Throws<IOException>(() => new FileStream(archive, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
            Assert.Throws<IOException>(() => File.Delete(archive));
            Assert.Throws<IOException>(() => File.Move(archive, archive + ".moved"));
            using var reader = new StreamReader(payload.OpenRead("Raven.exe"));
            Assert.Equal("payload:Raven.exe", reader.ReadToEnd());
        }
        using var writable = new FileStream(archive, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("folder/../../outside.txt")]
    [InlineData("/outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("folder/file.txt:stream")]
    [InlineData("folder/./data.txt")]
    [InlineData("folder//data.txt")]
    [InlineData("folder/.. /data.txt")]
    [InlineData("folder/file.txt.")]
    [InlineData("folder/file.txt ")]
    [InlineData("folder/CON.txt")]
    [InlineData("folder/LPT1.bin")]
    [InlineData("folder/COM¹.bin")]
    public void UnsafeWindowsPathsAreRejected(string path)
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe", path);
        Assert.Throws<InvalidDataException>(() => { using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles()); });
    }

    [Theory]
    [InlineData("assets/data.bin", "ASSETS/DATA.BIN")]
    [InlineData("assets/data.bin", "assets\\data.bin")]
    [InlineData("Raven.exe", "Raven.exe")]
    [InlineData("assets", "assets/data.bin")]
    public void DuplicateAliasesOrFileDirectoryConflictsAreRejected(string first, string second)
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe", first, second);
        Assert.Throws<InvalidDataException>(() => { using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles()); });
    }

    [Theory]
    [InlineData("Raven.exe")]
    [InlineData("Raven.Updater.exe")]
    public void BothExecutablesAreRequired(string onlyFile)
    {
        var archive = CreateArchive(onlyFile);
        Assert.Throws<InvalidDataException>(() => { using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles()); });
    }

    [Theory]
    [InlineData(unchecked((int)0xA1FF0000))]
    [InlineData((int)FileAttributes.ReparsePoint)]
    public void LinkEntriesAreRejected(int attributes)
    {
        var archive = CreateArchive("Raven.exe", "Raven.Updater.exe", "linked-file");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.GetEntry("linked-file")!.ExternalAttributes = attributes;

        Assert.Throws<InvalidDataException>(() => { using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles()); });
    }

    [Fact]
    public void SingleEnclosingDirectoryIsRemoved()
    {
        var archive = CreateArchive("release/", "release/Raven.exe", "release/Raven.Updater.exe", "release/assets/data.bin");
        using var payload = ZipUpdatePayload.Open(archive, Digest(archive), new SelfUpdateFiles());

        Assert.Equal(3, payload.Files.Count);
        Assert.Contains("Raven.exe", payload.Files);
        Assert.Contains(Path.Combine("assets", "data.bin"), payload.Files);
        using var reader = new StreamReader(payload.OpenRead("Raven.exe"));
        Assert.Equal("payload:release/Raven.exe", reader.ReadToEnd());
    }

    private string CreateArchive(params string[] names)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in names)
        {
            var entry = archive.CreateEntry(name);
            if (!name.EndsWith('/'))
            {
                using var writer = new StreamWriter(entry.Open());
                writer.Write("payload:" + name);
            }
        }
        return path;
    }

    private static string Digest(string path) => "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
