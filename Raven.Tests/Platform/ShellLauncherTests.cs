using Raven.Core.Platform;
using Raven.Hosting;

namespace Raven.Tests.Platform;

public class ShellLauncherTests
{
    public static TheoryData<string[]> PreviousRelaunchArguments { get; } = new()
    {
        new[] { "--wait-for-pid", "7", "two words" },
        new[] { "--wait-for-pid", "7", "two words", "--wait-for-pid", "8" },
        new[] { "two words", "--wait-for-pid" },
    };

    [Theory]
    [MemberData(nameof(PreviousRelaunchArguments))]
    public void ElevatedRelaunch_AfterAnEarlierRelaunch_WaitsForItsCurrentParent(string[] args)
    {
        var start = ShellLauncher.CreateElevatedStartInfo(@"C:\app\Raven.exe", args, processId: 42);

        Assert.Equal(42, LaunchArgs.Parse(start.ArgumentList.ToArray()).WaitForPid);
        Assert.Equal(["two words", "--wait-for-pid", "42"], start.ArgumentList);
    }

    [Fact]
    public void ElevatedRelaunch_MalformedParentArgument_PreservesOtherArguments()
    {
        var args = new[] { "--wait-for-pid", "--other", "two words", "say \"hi\"" };
        var start = ShellLauncher.CreateElevatedStartInfo(@"C:\app\Raven.exe", args, processId: 42);

        Assert.Equal(["--other", "two words", "say \"hi\"", "--wait-for-pid", "42"], start.ArgumentList);
        Assert.Equal(42, LaunchArgs.Parse(start.ArgumentList.ToArray()).WaitForPid);
    }

    [Fact]
    public void ElevatedRelaunch_PreservesArgumentsWithoutManualQuoting_AndWaitsForParent()
    {
        var args = new[] { "plain", "two words", "say \"hi\"", "", @"C:\trailing slash\" };
        var start = ShellLauncher.CreateElevatedStartInfo(@"C:\app\Raven.exe", args, processId: 42);
        Assert.Equal("runas", start.Verb);
        Assert.True(start.UseShellExecute);
        Assert.Empty(start.Arguments);
        Assert.Equal(args.Concat(["--wait-for-pid", "42"]), start.ArgumentList);
    }
}
