using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public class LaunchArgsTests
{
    [Theory]
    [InlineData(new string[] { }, null)]
    [InlineData(new[] { "--wait-for-pid", "1234" }, 1234)]
    [InlineData(new[] { "other", "--wait-for-pid", "1234" }, 1234)]
    [InlineData(new[] { "--wait-for-pid" }, null)]
    [InlineData(new[] { "--wait-for-pid", "invalid" }, null)]
    [InlineData(new[] { "--wait-for-pid", "2147483648" }, null)]
    public void WaitForPid_KeepsTheExistingParsingRules(string[] args, int? expected)
    {
        Assert.Equal(expected, LaunchArgs.Parse(args).WaitForPid);
    }

    [Fact]
    public void Parse_BackgroundUpdate()
    {
        var launch = LaunchArgs.Parse(["--background-update"]);

        Assert.True(launch.BackgroundUpdate);
        Assert.Null(launch.WaitForPid);
    }

    [Fact]
    public void Parse_Default_IsAUiLaunch()
    {
        Assert.False(LaunchArgs.Parse([]).BackgroundUpdate);
    }
}
