using Raven.Core.Platform;

namespace Raven.Core.Tests.Platform;

public class ShellLauncherTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("", "\"\"")]
    public void ArgumentsAreQuotedForTheCommandLine(string arg, string expected) =>
        Assert.Equal(expected, ShellLauncher.QuoteArg(arg));

    [Fact]
    public void TheElevatedRelaunch_WaitsForThisProcess()
    {
        var args = ShellLauncher.ElevatedRelaunchArguments(["--flag", "a b"], processId: 42);

        Assert.Equal("--flag \"a b\" --wait-for-pid 42", args);
    }
}
