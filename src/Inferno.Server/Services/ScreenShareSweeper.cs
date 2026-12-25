using Inferno.Server.Endpoints;
using Inferno.Server.Hubs;
using Inferno.Shared.Realtime;
using Microsoft.AspNetCore.SignalR;

namespace Inferno.Server.Services;

/// <summary>
/// Tells rooms about screen shares that ended because their owner stopped
/// sending frames (see <see cref="ScreenShareService.CollectExpired"/>).
/// Without it a share was only dropped when somebody next touched the room's
/// share, and nobody was told.
/// </summary>
public sealed class ScreenShareSweeper(
    ScreenShareService shares,
    ChannelService channels,
    IHubContext<ChatHub> hub,
    TimeProvider timeProvider,
    ILogger<ScreenShareSweeper> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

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
        foreach (var info in shares.CollectExpired())
        {
            try
            {
                await ScreenShareEndpoints.NotifyAsync(
                    channels,
                    hub,
                    info.ChannelId,
                    RealtimeNames.ClientEvents.ScreenShareStopped,
                    info,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not announce the end of the screen share in {ChannelId}.", info.ChannelId);
            }
        }
    }
}
