using Windows.Networking.Connectivity;

namespace Raven.Tests.Platform;

public sealed class DeviceConditionsTests
{
    [Theory]
    [InlineData(NetworkCostType.Unrestricted, false, false, false)]
    [InlineData(NetworkCostType.Unknown, false, false, false)]
    [InlineData(NetworkCostType.Fixed, false, false, true)]
    [InlineData(NetworkCostType.Variable, false, false, true)]
    [InlineData(NetworkCostType.Unrestricted, true, false, true)]
    [InlineData(NetworkCostType.Unrestricted, false, true, true)]
    public void IsMetered(NetworkCostType type, bool roaming, bool overLimit, bool expected) =>
        Assert.Equal(expected, DeviceConditions.IsMetered(type, roaming, overLimit));
}
