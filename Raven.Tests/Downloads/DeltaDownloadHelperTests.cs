using System.Security.Cryptography;

namespace Raven.Tests.Downloads;

public sealed class DeltaDownloadHelperTests : IDisposable
{
    private const int BlockSize = 4096;

    private static readonly HttpClient s_http = new();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raven-delta-tests-" + Guid.NewGuid().ToString("N"));
    private readonly LocalHttpServer _server = new() { HonorRanges = true };

    public DeltaDownloadHelperTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _server.Dispose();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string LocalPath => Path.Combine(_dir, "package.msix");

    private static byte[] Body(int length, byte seed)
    {
        var body = new byte[length];
        for (var i = 0; i < length; i++)
            body[i] = (byte)(seed + i * 31);
        return body;
    }

    private static BlockMap BlockMapOf(byte[] remote) =>
        new(BlockSize, remote.Chunk(BlockSize).Select(b => Convert.ToBase64String(SHA256.HashData(b))).ToList());

    private Task PatchAsync(byte[] remote) =>
        DeltaDownloadHelper.PatchFileAsync(
            s_http, _server.Url("pkg"), LocalPath, BlockMapOf(remote), remote.Length, TestContext.Current.CancellationToken);

    [Fact]
    public async Task UnknownRemoteLength_UsesAFullDownload()
    {
        var remote = Body(2 * BlockSize + 17, 4);
        await File.WriteAllBytesAsync(LocalPath, remote, TestContext.Current.CancellationToken);
        _server.Respond = _ => (200, remote);
        await DeltaDownloadHelper.PatchFileAsync(s_http, _server.Url("pkg"), LocalPath, BlockMapOf(remote),
            null, TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(_server.Requests).Range);
        Assert.Equal(remote, File.ReadAllBytes(LocalPath));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(16 * 1024 * 1024 + 1)]
    public async Task InvalidBlockSize_FallsBackBeforeHashingLocalFile(int blockSize)
    {
        byte[] remote = [42];
        await File.WriteAllBytesAsync(LocalPath, [0], TestContext.Current.CancellationToken);
        _server.Respond = _ => (200, remote);
        var map = new BlockMap(blockSize, [Convert.ToBase64String(SHA256.HashData(remote))]);
        var hashedBlocks = 0;

        await DeltaDownloadHelper.PatchFileAsync(s_http, _server.Url("pkg"), LocalPath, map,
            remote.Length, TestContext.Current.CancellationToken, onLocalBlockHashed: () => hashedBlocks++);

        Assert.Equal(0, hashedBlocks);
        Assert.Null(Assert.Single(_server.Requests).Range);
        Assert.Equal(remote, File.ReadAllBytes(LocalPath));
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(16 * 1024 * 1024)]
    public async Task SupportedBlockSize_HashesMatchingLocalFileWithoutDownloading(int blockSize)
    {
        byte[] remote = [42];
        await File.WriteAllBytesAsync(LocalPath, remote, TestContext.Current.CancellationToken);
        var map = new BlockMap(blockSize, [Convert.ToBase64String(SHA256.HashData(remote))]);
        var hashedBlocks = 0;

        await DeltaDownloadHelper.PatchFileAsync(s_http, _server.Url("pkg"), LocalPath, map,
            remote.Length, TestContext.Current.CancellationToken, onLocalBlockHashed: () => hashedBlocks++);

        Assert.Equal(1, hashedBlocks);
        Assert.Empty(_server.Requests);
        Assert.Equal(remote, File.ReadAllBytes(LocalPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidRangeResponse_FallsBackToFullDownload(bool wrongContentRange)
    {
        var remote = Body(3 * BlockSize + 123, 5);
        var local = remote.ToArray();
        local[BlockSize + 7] ^= 0xFF;
        await File.WriteAllBytesAsync(LocalPath, local, TestContext.Current.CancellationToken);
        _server.HonorRanges = wrongContentRange;
        _server.WrongContentRange = wrongContentRange;
        _server.Respond = _ => (200, remote);
        await PatchAsync(remote);
        Assert.Equal(remote, File.ReadAllBytes(LocalPath));
        Assert.Null(_server.Requests[^1].Range);
    }

    [Fact]
    public async Task RejectedRange_FallsBackToFullDownload()
    {
        var remote = Body(2 * BlockSize + 17, 8);
        await File.WriteAllBytesAsync(LocalPath, new byte[remote.Length], TestContext.Current.CancellationToken);
        _server.Respond = _ => _server.Requests[^1].Range is not null ? (416, []) : (200, remote);
        await PatchAsync(remote);
        Assert.Equal(remote, File.ReadAllBytes(LocalPath));
        Assert.Null(_server.Requests[^1].Range);
    }

    // Bug 1: a merged range over 2 GiB overflowed the int length, so every retry failed.
    [Fact]
    public void MergedRangesOverTwoGiB_FitInOnePatch()
    {
        const int blockSize = 64 * 1024;
        const int blocks = 40_000; // 2.44 GiB
        long total = (long)blocks * blockSize - 100;

        var patch = Assert.Single(DeltaDownloadHelper.BuildMergedPatches([.. Enumerable.Range(0, blocks)], blocks, blockSize, total));

        Assert.Equal(0, patch.Offset);
        Assert.Equal(total, patch.Length);
    }

    [Fact]
    public void DistantChangedBlocks_AreSeparatePatches_EndingAtTheRemoteLength()
    {
        var patches = DeltaDownloadHelper.BuildMergedPatches([0, 100], expectedBlocks: 101, blockSize: BlockSize, totalLength: 100L * BlockSize + 10);

        Assert.Equal([new(0, BlockSize), new(100L * BlockSize, 10)], patches);
    }

    [Fact]
    public async Task ChangedBlocks_AreDownloadedAndWritten()
    {
        var remote = Body(3 * BlockSize + 123, seed: 1);
        var local = remote.ToArray();
        local[BlockSize + 5] ^= 0xFF;
        await File.WriteAllBytesAsync(LocalPath, local, TestContext.Current.CancellationToken);
        _server.Respond = _ => (200, remote);

        await PatchAsync(remote);

        Assert.Equal(remote, await File.ReadAllBytesAsync(LocalPath, TestContext.Current.CancellationToken));
    }

    // Bug 16: a patched file was never truncated, so trailing bytes from an older, longer file stayed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALongerLocalFile_IsCutToTheRemoteLength(bool alsoChangeABlock)
    {
        var remote = Body(2 * BlockSize + 100, seed: 7);
        var local = remote.Concat(Body(5000, seed: 3)).ToArray();
        if (alsoChangeABlock)
            local[10] ^= 0xFF;
        await File.WriteAllBytesAsync(LocalPath, local, TestContext.Current.CancellationToken);
        _server.Respond = _ => (200, remote);

        await PatchAsync(remote);

        Assert.Equal(remote, await File.ReadAllBytesAsync(LocalPath, TestContext.Current.CancellationToken));
    }
}
