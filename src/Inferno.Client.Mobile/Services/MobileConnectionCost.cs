using Inferno.Client.Services;

namespace Inferno.Client.Mobile.Services;

/// <summary>
/// The phone's connection as the platform reports it
/// (<see cref="MobilePlatform.IsMeteredConnection"/>). Unknown counts as
/// metered: then nothing is loaded that the user did not ask for.
/// </summary>
public sealed class MobileConnectionCost : IConnectionCost
{
    public bool IsMetered
    {
        get
        {
            try
            {
                return MobilePlatform.IsMeteredConnection ?? true;
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Could not tell whether the connection is metered.");
                return true;
            }
        }
    }
}
