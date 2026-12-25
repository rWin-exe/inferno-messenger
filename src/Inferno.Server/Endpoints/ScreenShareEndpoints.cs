using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Server.Hubs;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Endpoints;

public static class ScreenShareEndpoints
{
    public static IEndpointRouteBuilder MapScreenShareEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/screenshare")
            .RequireAuthorization()
            .WithTags("ScreenShare");

        group.MapGet("/{channelId:guid}", async (
            Guid channelId,
            HttpContext context,
            ScreenShareService shares,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var info = await shares.GetInfoAsync(userId.Value, channelId, cancellationToken);
            return info is null ? Results.NoContent() : Results.Ok(info);
        })
        .RequireRateLimiting("public");

        group.MapPost("/{channelId:guid}/start", async (
            Guid channelId,
            HttpContext context,
            ScreenShareService shares,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            IDbContextFactory<InfernoDbContext> dbFactory,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // Muted users may neither post nor join voice; a screen share is
            // a broadcast to the room as well.
            async Task<bool> IsMutedAsync()
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                var mutedUntil = await db.Users.AsNoTracking()
                    .Where(user => user.Id == userId.Value)
                    .Select(user => user.MutedUntil)
                    .FirstOrDefaultAsync(cancellationToken);
                return mutedUntil > timeProvider.GetUtcNow();
            }

            if (await IsMutedAsync())
            {
                throw new ChatException("muted", "You are muted by a moderator.");
            }

            var ownerName = context.User.FindFirst("display_name")?.Value ?? "Inferno";
            var info = await shares.StartAsync(userId.Value, ownerName, channelId, cancellationToken);

            // A mute that landed while the share was being created stopped
            // only the shares that existed then.
            if (await IsMutedAsync())
            {
                shares.Stop(userId.Value, channelId);
                throw new ChatException("muted", "You are muted by a moderator.");
            }
            await NotifyAsync(
                channels,
                hub,
                channelId,
                RealtimeNames.ClientEvents.ScreenShareStarted,
                info,
                cancellationToken);
            return Results.Ok(info);
        })
        .RequireRateLimiting("public");

        group.MapDelete("/{channelId:guid}", async (
            Guid channelId,
            HttpContext context,
            ScreenShareService shares,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var info = shares.Stop(userId.Value, channelId);
            if (info is not null)
            {
                await NotifyAsync(
                    channels,
                    hub,
                    channelId,
                    RealtimeNames.ClientEvents.ScreenShareStopped,
                    info,
                    cancellationToken);
            }

            return Results.NoContent();
        })
        .RequireRateLimiting("public");

        group.MapPost("/{channelId:guid}/frame", async (
            Guid channelId,
            HttpRequest request,
            HttpContext context,
            ScreenShareService shares,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            if (request.ContentLength > ScreenShareService.MaxFrameBytes)
            {
                return Results.BadRequest(new { code = "screen_frame_invalid" });
            }

            // Before the body is read: any signed-in caller could otherwise
            // park megabytes per slowly sent request, sharing or not.
            if (!shares.IsSharing(userId.Value, channelId))
            {
                throw new ChatException("screen_share_not_found", "No screen share is active.");
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > ScreenShareService.MaxFrameBytes)
                {
                    return Results.BadRequest(new { code = "screen_frame_invalid" });
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            var info = await shares.UploadFrameAsync(
                userId.Value,
                channelId,
                buffer.ToArray(),
                cancellationToken);
            return Results.Ok(info);
        })
        .RequireRateLimiting("screen")
        .WithMaxRequestBodySize(ScreenShareService.MaxFrameBytes);

        group.MapGet("/{channelId:guid}/frame", async (
            Guid channelId,
            HttpContext context,
            ScreenShareService shares,
            RealtimeRateLimiter rateLimiter,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            if (!rateLimiter.AllowScreenFrame(userId.Value))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: "Too many requests",
                    extensions: new Dictionary<string, object?> { ["code"] = "rate_limited" });
            }

            var frame = await shares.GetFrameAsync(userId.Value, channelId, cancellationToken);
            if (frame is null)
            {
                return Results.NoContent();
            }

            // Viewers poll faster than most shares produce frames. With the
            // ETag an unchanged frame costs a 304 instead of up to 2 MiB.
            var etag = $"\"{frame.Info.StartedAt.UtcTicks:x}-{frame.Info.Version}\"";
            context.Response.Headers.ETag = etag;
            context.Response.Headers.CacheControl = "no-cache";
            if (context.Request.Headers.IfNoneMatch.Contains(etag))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            // The request budget above counts starts; this bounds what one
            // account can have in flight at the same time.
            if (!shares.TryBeginFrameRead(userId.Value))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: "Too many requests",
                    extensions: new Dictionary<string, object?> { ["code"] = "rate_limited" });
            }

            try
            {
                await ScreenShareService.WriteFrameAsync(context, frame.Bytes);
            }
            finally
            {
                shares.EndFrameRead(userId.Value);
            }

            return Results.Empty;
        });

        return app;
    }

    internal static async Task NotifyAsync(
        ChannelService channels,
        IHubContext<ChatHub> hub,
        Guid channelId,
        string eventName,
        object payload,
        CancellationToken cancellationToken)
    {
        var audience = await channels.GetAudienceAsync(channelId, cancellationToken);
        if (audience is null)
        {
            return;
        }

        if (!audience.IsPrivate)
        {
            await hub.Clients.All.SendAsync(eventName, payload, cancellationToken);
            return;
        }

        var groups = audience.MemberIds.Select(RealtimeNames.UserGroup).ToArray();
        if (groups.Length > 0)
        {
            await hub.Clients.Groups(groups).SendAsync(eventName, payload, cancellationToken);
        }
    }
}
