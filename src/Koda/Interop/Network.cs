using System;
using Windows.Networking.Connectivity;

namespace Koda.Interop;

/// <summary>What Windows knows about the connection.</summary>
internal static class Network
{
    /// <summary>True as well when Windows can't tell: only a sure "no" holds anything back.</summary>
    public static bool IsOnline
    {
        get
        {
            try
            {
                return NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel()
                    is NetworkConnectivityLevel.InternetAccess or NetworkConnectivityLevel.ConstrainedInternetAccess;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    /// <summary>A connection paid for by the byte, or near its limit.</summary>
    public static bool IsMetered
    {
        get
        {
            try
            {
                return NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is { } cost
                    && (cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable || cost.Roaming || cost.OverDataLimit);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
