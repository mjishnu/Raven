namespace Raven.Core.Tests.Downloads;

public class FileHashTests
{
    [Theory]
    [InlineData("CGwoSgSLC0hZv3XqC2FND/x/aXM=", 20)] // FE3: base64 SHA-1
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", 32)] // installer: hex SHA-256
    [InlineData("da39a3ee5e6b4b0d3255bfef95601890afd80709", 20)] // hex SHA-1
    public void PublishedDigests_AreRecognized(string digest, int length)
    {
        Assert.True(FileHash.TryDecode(digest, out var bytes));
        Assert.Equal(length, bytes.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("main-digest")]
    [InlineData("AAAA")]
    public void AnythingElse_CantBeChecked(string? digest) => Assert.False(FileHash.TryDecode(digest, out _));
}
