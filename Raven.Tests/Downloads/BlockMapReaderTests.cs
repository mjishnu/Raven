using Raven.Core.Downloads;

namespace Raven.Tests.Downloads;

public class BlockMapReaderTests
{
    private const string Ns = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable";

    [Theory]
    [InlineData(65536)]
    [InlineData(16 * 1024 * 1024)]
    public void Parse_ReadsBlockSizeAndHashes(int blockSize)
    {
        var map = BlockMapReader.Parse(
            $"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="{blockSize}"><Block Hash="aa"/><Block Hash="bb"/></AppxBlockTable></BlockMap>""");

        Assert.Equal(blockSize, map.BlockSize);
        Assert.Equal(["aa", "bb"], map.BlockHashes);
    }

    [Theory]
    [InlineData(16 * 1024 * 1024 + 1)]
    [InlineData(int.MaxValue)]
    public void Parse_RejectsOversizedBlocks(int blockSize) =>
        Assert.Throws<FormatException>(() => BlockMapReader.Parse(
            $"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="{blockSize}"><Block Hash="aa"/></AppxBlockTable></BlockMap>"""));

    [Theory]
    [InlineData($"""<BlockMap xmlns="{Ns}"></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="0"><Block Hash="aa"/></AppxBlockTable></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="abc"><Block Hash="aa"/></AppxBlockTable></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="65536"></AppxBlockTable></BlockMap>""")]
    public void Parse_RejectsInvalidBlockMaps(string xml) =>
        Assert.Throws<FormatException>(() => BlockMapReader.Parse(xml));
}
