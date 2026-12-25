using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Hubs;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

/// <summary>
/// Announces members as offline once the grace period after a broken
/// connection has passed without them coming back (see
/// <see cref="PresenceService"/>).
/// </summary>
public sealed class PresenceSweeper(
    PresenceService presence,
    IHubContext<ChatHub> hub,
    TimeProvider timeProvider,
    ILogger<PresenceSweeper> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SweepAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        foreach (var userId in presence.CollectExpired())
        {
            try
            {
                await hub.Clients.All.SendAsync(
                    RealtimeNames.ClientEvents.PresenceRemoved,
                    userId,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not announce {UserId} as offline.", userId);
            }
        }
    }
}
