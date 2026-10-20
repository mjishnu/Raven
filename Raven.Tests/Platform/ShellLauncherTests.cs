using Raven.Core.Platform;

namespace Raven.Tests.Platform;

public class ShellLauncherTests
{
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
