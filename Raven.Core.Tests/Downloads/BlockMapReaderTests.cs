using Raven.Core.Downloads;

namespace Raven.Core.Tests.Downloads;

public class BlockMapReaderTests
{
    private const string Ns = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/AppxWUBlockTable";

    [Fact]
    public void Parse_ReadsBlockSizeAndHashes()
    {
        var map = BlockMapReader.Parse(
            $"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="65536"><Block Hash="aa"/><Block Hash="bb"/></AppxBlockTable></BlockMap>""");

        Assert.Equal(65536, map.BlockSize);
        Assert.Equal(["aa", "bb"], map.BlockHashes);
    }

    [Theory]
    [InlineData($"""<BlockMap xmlns="{Ns}"></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="0"><Block Hash="aa"/></AppxBlockTable></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="abc"><Block Hash="aa"/></AppxBlockTable></BlockMap>""")]
    [InlineData($"""<BlockMap xmlns="{Ns}"><AppxBlockTable BlockSize="65536"></AppxBlockTable></BlockMap>""")]
    public void Parse_RejectsInvalidBlockMaps(string xml) =>
        Assert.Throws<FormatException>(() => BlockMapReader.Parse(xml));
}
