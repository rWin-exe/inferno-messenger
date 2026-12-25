using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Server.Auth;
using Inferno.Server.Hubs;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Endpoints;

public static class ChannelEndpoints
{
    /// <summary>
    /// Tells the member's devices that a room became visible to the account.
    /// Creating or joining a private room on one device sent nothing: the
    /// other devices did not know the room until they reconnected, and its
    /// messages arrived there without a room to count or notify them in.
    /// </summary>
    private static Task NotifyOwnDevicesAsync(IHubContext<ChatHub> hub, Guid userId, Guid channelId) =>
        hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
            RealtimeNames.ClientEvents.ChannelAccessChanged,
            channelId,
            CancellationToken.None);

    public static IEndpointRouteBuilder MapChannelEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/channels")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Rooms");

        group.MapGet("", async (
            HttpContext context,
            ChannelService channels,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(await channels.GetAllAsync(userId.Value, cancellationToken));
        });

        group.MapPost("/{channelId:guid}/messages", async (
            Guid channelId,
            QuickReplyRequest request,
            HttpContext context,
            ChatService chats,
            RealtimeRateLimiter rateLimiter,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // The same budget as sending over the realtime connection.
            if (!rateLimiter.AllowMessage(userId.Value))
            {
                throw new ChatException(
                    "rate_limited",
                    "You are sending too fast. Wait a moment.",
                    StatusCodes.Status429TooManyRequests);
            }

            try
            {
                var delivery = await chats.SendWithAttachmentsAsync(
                    userId.Value,
                    channelId,
                    request.Content,
                    request.ClientNonce,
                    null,
                    request.EncryptedContent,
                    request.ReplyToMessageId,
                    cancellationToken);

                if (delivery.Audience.IsPrivate)
                {
                    var groups = delivery.Audience.MemberIds
                        .Select(RealtimeNames.UserGroup)
                        .ToArray();
                    if (groups.Length > 0)
                    {
                        await hub.Clients.Groups(groups).SendAsync(
                            RealtimeNames.ClientEvents.ReceiveMessage,
                            delivery.Message,
                            cancellationToken);
                    }
                }
                else
                {
                    await hub.Clients.All.SendAsync(
                        RealtimeNames.ClientEvents.ReceiveMessage,
                        delivery.Message,
                        cancellationToken);
                }

                return Results.Ok(delivery.Message);
            }
            catch (ChatException exception)
            {
                return Results.BadRequest(new { code = exception.Code, detail = exception.Message });
            }
        });

        group.MapGet("/{channelId:guid}/messages", async (
            Guid channelId,
            DateTimeOffset? before,
            Guid? beforeId,
            DateTimeOffset? after,
            Guid? afterId,
            int? limit,
            HttpContext context,
            ChatService chats,
            InfernoLimits limits,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // "after" reads towards the present (oldest first); without
            // it the page ends before "before" (or is the newest one).
            if (after is { } newerThan)
            {
                return Results.Ok(await chats.GetNewerAsync(
                    userId.Value,
                    channelId,
                    newerThan,
                    afterId,
                    limit ?? limits.MessagePageSize,
                    cancellationToken));
            }

            var page = await chats.GetHistoryAsync(
                userId.Value,
                channelId,
                before,
                beforeId,
                limit ?? limits.MessagePageSize,
                cancellationToken);
            return Results.Ok(page);
        });

        group.MapPost("/private", async (
            PrivateRoomCreateRequest request,
            HttpContext context,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var created = await channels.CreatePrivateAsync(userId.Value, request, cancellationToken);
            await NotifyOwnDevicesAsync(hub, userId.Value, created.Id);
            return Results.Ok(created);
        });

        group.MapPost("/private/join", async (
            JoinPrivateRoomRequest request,
            HttpContext context,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var joined = await channels.JoinPrivateAsync(userId.Value, request, cancellationToken);
            await NotifyOwnDevicesAsync(hub, userId.Value, joined.Id);
            return Results.Ok(joined);
        });

        group.MapGet("/{channelId:guid}/messages/search", async (
            Guid channelId,
            string? q,
            int? limit,
            HttpContext context,
            ChatService chats,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await chats.SearchAsync(
                userId.Value,
                channelId,
                q,
                limit ?? 30,
                cancellationToken));
        });

        group.MapGet("/{channelId:guid}/members", async (
            Guid channelId,
            HttpContext context,
            ChannelService channels,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await channels.GetMembersAsync(userId.Value, channelId, cancellationToken));
        });

        // The disappearing-message timer of a private room: only its owner
        // sets it, signed with the owner's account identity. Every device of
        // every member is told.
        group.MapPut("/{channelId:guid}/timer", async (
            Guid channelId,
            DisappearingTimerDto? timer,
            HttpContext context,
            ChannelService channels,
            RealtimeRateLimiter rateLimiter,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // Told to every member like a message, so it costs like one.
            if (!rateLimiter.AllowMessage(userId.Value))
            {
                throw new ChatException(
                    "rate_limited",
                    "You are sending too fast. Wait a moment.",
                    StatusCodes.Status429TooManyRequests);
            }

            var change = await channels.SetTimerAsync(userId.Value, channelId, timer, cancellationToken);
            await DisappearingTimers.NotifyAsync(hub, change);
            return Results.NoContent();
        });

        // Every change of the timer, for the lines in the room's history:
        // the newest, oldest first, as the owner signed them.
        group.MapGet("/{channelId:guid}/timer/changes", async (
            Guid channelId,
            HttpContext context,
            ChannelService channels,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await channels.GetTimerChangesAsync(userId.Value, channelId, cancellationToken));
        });

        // The owner's app drew the new code; the server gets its lookup value
        // and the list that names its invitation.
        group.MapPost("/{channelId:guid}/rotate-code", async (
            Guid channelId,
            RotateRoomCodeRequest request,
            HttpContext context,
            ChannelService channels,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await channels.RotateJoinCodeAsync(userId.Value, channelId, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/{channelId:guid}/members/{userId:guid}", async (
            Guid channelId,
            Guid userId,
            HttpContext context,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            // Only a real change is announced. Repeating the call for someone
            // who already is (or never was) a member made every device of
            // that member reload its room list each time, and used up the
            // member's own request budget with it.
            if (await channels.AddMemberAsync(actorId.Value, channelId, userId, cancellationToken))
            {
                await hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                    RealtimeNames.ClientEvents.ChannelAccessChanged,
                    channelId,
                    CancellationToken.None);
            }

            return Results.NoContent();
        });

        group.MapDelete("/{channelId:guid}/members/{userId:guid}", async (
            Guid channelId,
            Guid userId,
            HttpContext context,
            ChannelService channels,
            VoiceSessionManager voiceSessions,
            PresenceService presence,
            IHubContext<ChatHub> hub,
            PresenceNotifier presenceNotifier,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var removed = await channels.RemoveMemberAsync(actorId.Value, channelId, userId, cancellationToken);

            // The membership is gone: what follows must not depend on the
            // caller staying connected.
            var session = voiceSessions.GetByUser(userId);
            if (session is not null && session.ChannelId == channelId)
            {
                voiceSessions.Remove(session);
            }

            // Also without a session: a join that raced the removal has
            // already taken its own session away and would leave the member
            // listed in the room's voice.
            if (presence.Get(userId)?.VoiceChannelId == channelId &&
                presence.ClearVoice(userId) is { } state)
            {
                await presenceNotifier.PublishAsync(state, CancellationToken.None);
            }

            if (removed)
            {
                await hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                    RealtimeNames.ClientEvents.ChannelAccessChanged,
                    channelId,
                    CancellationToken.None);
            }

            return Results.NoContent();
        });

        group.MapDelete("/{channelId:guid}", async (
            Guid channelId,
            HttpContext context,
            ChannelService channels,
            VoiceSessionManager voiceSessions,
            PresenceService presence,
            IHubContext<ChatHub> hub,
            PresenceNotifier presenceNotifier,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var audience = await channels.GetAudienceAsync(channelId, cancellationToken)
                           ?? throw new ChatException("channel_not_found", "Channel not found.");
            await channels.DeletePrivateAsync(actorId.Value, channelId, cancellationToken);

            var removedSessions = voiceSessions.RemoveByChannel(channelId);
            foreach (var session in removedSessions)
            {
                var state = presence.ClearVoice(session.UserId, session.ConnectionId);
                if (state is not null)
                {
                    await presenceNotifier.PublishAsync(state, cancellationToken);
                }
            }

            if (audience.IsPrivate)
            {
                var groups = audience.MemberIds.Select(RealtimeNames.UserGroup).ToArray();
                if (groups.Length > 0)
                {
                    await hub.Clients.Groups(groups).SendAsync(
                        RealtimeNames.ClientEvents.ChannelDeleted,
                        channelId,
                        cancellationToken);
                }
            }
            return Results.NoContent();
        });

        var admin = app.MapGroup("/api/admin")
            .RequireAuthorization(policy => policy.RequireRole(InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Administration");

        admin.MapPost("/channels", async (
            CreateChannelRequest request,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var channel = await channels.CreateAsync(request, cancellationToken);
            await hub.Clients.All.SendAsync(
                RealtimeNames.ClientEvents.ChannelCreated,
                channel,
                cancellationToken);
            return Results.Ok(channel);
        });

        admin.MapPatch("/channels/{channelId:guid}", async (
            Guid channelId,
            UpdateChannelRequest request,
            ChannelService channels,
            IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var channel = await channels.UpdateAsync(channelId, request, cancellationToken);
            // A private room's name, topic and owner are for its members only.
            var audience = await channels.GetAudienceAsync(channelId, cancellationToken);
            await SendToAudienceAsync(hub, audience, RealtimeNames.ClientEvents.ChannelUpdated, channel, cancellationToken);
            return Results.Ok(channel);
        });

        admin.MapDelete("/channels/{channelId:guid}", async (
            Guid channelId,
            ChannelService channels,
            VoiceSessionManager voiceSessions,
            PresenceService presence,
            IHubContext<ChatHub> hub,
            PresenceNotifier presenceNotifier,
            CancellationToken cancellationToken) =>
        {
            var audience = await channels.GetAudienceAsync(channelId, cancellationToken);
            await channels.DeleteAsync(channelId, cancellationToken);

            var removedSessions = voiceSessions.RemoveByChannel(channelId);
            foreach (var session in removedSessions)
            {
                var state = presence.ClearVoice(session.UserId, session.ConnectionId);
                if (state is not null)
                {
                    await presenceNotifier.PublishAsync(state, cancellationToken);
                }
            }

            await SendToAudienceAsync(hub, audience, RealtimeNames.ClientEvents.ChannelDeleted, channelId, cancellationToken);
            return Results.NoContent();
        });

        admin.MapGet("/users", async (
            UserService users,
            PresenceService presence,
            CancellationToken cancellationToken) =>
            Results.Ok(await users.GetAdminUsersAsync(presence, cancellationToken)));

        admin.MapGet("/invites", async (
            InviteService invites,
            CancellationToken cancellationToken) =>
            Results.Ok(await invites.ListAsync(cancellationToken)));

        admin.MapPost("/invites", async (
            CreateInviteRequest request,
            HttpContext context,
            InviteService invites,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var displayName = context.User.FindFirst("display_name")?.Value ?? "Admin";
            var invite = await invites.CreateAsync(userId.Value, displayName, request, cancellationToken);
            return Results.Ok(invite);
        });

        admin.MapDelete("/invites/{inviteId:guid}", async (
            Guid inviteId,
            InviteService invites,
            CancellationToken cancellationToken) =>
        {
            var invite = await invites.RevokeAsync(inviteId, cancellationToken);
            return invite is null ? Results.NotFound() : Results.Ok(invite);
        });

        admin.MapGet("/stats", async (
            PresenceService presence,
            VoiceSessionManager voiceSessions,
            VoiceRelayStats voiceRelay,
            IDbContextFactory<InfernoDbContext> dbFactory,
            ServerRuntime runtime,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var rooms = await db.Channels.CountAsync(cancellationToken);
            return Results.Ok(new ServerStatsDto(
                presence.OnlineCount,
                rooms,
                voiceSessions.Count,
                timeProvider.GetUtcNow() - runtime.StartedAt,
                voiceRelay.Snapshot()));
        });

        return app;
    }

    private static async Task SendToAudienceAsync(
        IHubContext<ChatHub> hub,
        ChannelAudience? audience,
        string eventName,
        object payload,
        CancellationToken cancellationToken)
    {
        if (audience is null)
        {
            // The room is gone (deleted concurrently). Treating that as a
            // public room sent a private room's name, topic and owner to
            // everyone.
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
