using Windows.Networking.Connectivity;
using Windows.System.Power;

namespace Raven.Core.Platform;

/// <summary>Device states the background update waits out when the user asks it to.</summary>
public interface IDeviceConditions
{
    bool IsOnMeteredConnection();

    bool IsBatterySaverOn();
}

/// <summary>Never throws: an unreadable condition counts as false.</summary>
public sealed class DeviceConditions : IDeviceConditions
{
    public bool IsOnMeteredConnection()
    {
        try
        {
            // No internet profile means no connection to pay for.
            var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
            return cost is not null && IsMetered(cost.NetworkCostType, cost.Roaming, cost.OverDataLimit);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool IsBatterySaverOn()
    {
        try
        {
            return PowerManager.EnergySaverStatus == EnergySaverStatus.On;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Fixed or Variable cost, roaming, or over the data limit. Unknown counts as unmetered.</summary>
    internal static bool IsMetered(NetworkCostType costType, bool roaming, bool overDataLimit) =>
        costType is NetworkCostType.Fixed or NetworkCostType.Variable || roaming || overDataLimit;
}
