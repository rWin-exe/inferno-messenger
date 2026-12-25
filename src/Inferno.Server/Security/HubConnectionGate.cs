using Inferno.Server.Auth;
using Inferno.Shared;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Security;

/// <summary>
/// Bounds the requests one account can hold open on the realtime hub. The
/// per-account limit of the hub itself (<see cref="InfernoLimits.MaxConnectionsPerUser"/>)
/// only applies once a connection has completed the SignalR handshake. A
/// WebSocket that never sends the handshake is held for the handshake timeout
/// (15 s) without counting: one account could open hundreds of them, fill the
/// server's connection limit and keep everybody else out, again and again.
/// This counts at the HTTP level, from the moment the request arrives.
/// </summary>
/// <remarks>
/// A WebSocket request lives as long as its connection; with long polling a
/// connection has one poll in flight and an occasional short send. The limit
/// leaves room for connections that are closing while their replacement
/// starts.
/// </remarks>
public sealed class HubConnectionGate(InfernoLimits limits)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, int> _open = [];

    public int LimitPerUser { get; } = (limits.MaxConnectionsPerUser * 2) + 4;

    public bool TryEnter(Guid userId)
    {
        lock (_gate)
        {
            var open = _open.GetValueOrDefault(userId);
            if (open >= LimitPerUser)
            {
                return false;
            }

            _open[userId] = open + 1;
            return true;
        }
    }

    public void Exit(Guid userId)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(userId, out var open))
            {
                return;
            }

            if (open <= 1)
            {
                _open.Remove(userId);
            }
            else
            {
                _open[userId] = open - 1;
            }
        }
    }

    public int OpenFor(Guid userId)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(userId);
        }
    }
}

public static class HubConnectionGateExtensions
{
    /// <summary>
    /// Counts the hub requests of the signed-in account (after
    /// authorization, so only accepted ones) and refuses those over the limit
    /// with 429. Negotiation is a short request of its own and not counted.
    /// </summary>
    public static IApplicationBuilder UseHubConnectionGate(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (!path.StartsWithSegments(RealtimeNames.HubPath, out var rest) ||
                rest.StartsWithSegments("/negotiate") ||
                context.User.UserId is not { } userId)
            {
                await next(context);
                return;
            }

            var gate = context.RequestServices.GetRequiredService<HubConnectionGate>();
            if (!gate.TryEnter(userId))
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(HubConnectionGate))
                    .LogWarning("Refused a realtime connection for {UserId}: {Limit} requests are open.", userId, gate.LimitPerUser);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }

            try
            {
                await next(context);
            }
            finally
            {
                gate.Exit(userId);
            }
        });
}
