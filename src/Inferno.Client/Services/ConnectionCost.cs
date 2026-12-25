namespace Inferno.Client.Services;

/// <summary>
/// Whether the device is on a connection that costs per megabyte (a phone on
/// mobile data). The app then loads nothing on its own that the user did not
/// ask for, such as the small pictures of image attachments.
/// </summary>
public interface IConnectionCost
{
    bool IsMetered { get; }
}

/// <summary>A desktop: its connection is never treated as metered.</summary>
public sealed class UnmeteredConnection : IConnectionCost
{
    public bool IsMetered => false;
}
