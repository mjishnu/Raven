namespace Raven.Core.Tests;

public class SmokeTests
{
    [Fact]
    public void CoreAssemblyLoads() =>
        Assert.Equal("Raven.Core", typeof(Raven.Core.CoreAssembly).Assembly.GetName().Name);
}
