using Inferno.Server.Configuration;

namespace Inferno.Server.Services;

/// <summary>
/// Closes realtime connections whose access token has expired and was not
/// renewed over the connection (<c>ChatHub.RenewAuthentication</c>). A
/// connection used to stay open for as long as its socket did: one opened
/// with an intercepted token kept receiving after the session it came from
/// had been signed out.
/// </summary>
public sealed class HubAuthenticationSweeper(
    HubConnectionRegistry connections,
    TimeProvider timeProvider,
    ILogger<HubAuthenticationSweeper> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Room for clock differences and for the renewal itself: clients renew
    /// about a minute before the expiry.
    /// </summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Sweep();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal int Sweep()
    {
        var closed = connections.AbortExpired(timeProvider.GetUtcNow() - Grace);
        if (closed > 0)
        {
            logger.LogInformation(
                "Closed {Connections} realtime connections whose access token expired without renewal.",
                closed);
        }

        return closed;
    }
}
