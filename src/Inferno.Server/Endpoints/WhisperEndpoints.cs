using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Auth;
using Inferno.Server.Hubs;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Endpoints;

public static class WhisperEndpoints
{
    public static IEndpointRouteBuilder MapWhisperEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/whispers")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Whispers");

        group.MapGet("", async (
            HttpContext context,
            [FromServices] WhisperService whispers,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await whispers.GetConversationsAsync(userId.Value, cancellationToken));
        });

        group.MapPost("/{otherUserId:guid}", async (
            Guid otherUserId,
            HttpContext context,
            [FromServices] WhisperService whispers,
            [FromServices] IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var (conversation, created) = await whispers.GetOrCreateAsync(
                userId.Value,
                otherUserId,
                cancellationToken);

            if (created)
            {
                var otherConversation = await whispers.GetConversationAsync(
                    otherUserId,
                    conversation.Id,
                    cancellationToken);

                await hub.Clients
                    .Group(RealtimeNames.UserGroup(userId.Value))
                    .SendAsync(RealtimeNames.ClientEvents.WhisperStarted, conversation, cancellationToken);

                if (otherConversation is not null)
                {
                    await hub.Clients
                        .Group(RealtimeNames.UserGroup(otherUserId))
                        .SendAsync(RealtimeNames.ClientEvents.WhisperStarted, otherConversation, cancellationToken);
                }
            }

            return Results.Ok(conversation);
        });

        group.MapPost("/{conversationId:guid}/messages", async (
            Guid conversationId,
            QuickReplyRequest request,
            HttpContext context,
            [FromServices] WhisperService whispers,
            [FromServices] RealtimeRateLimiter rateLimiter,
            [FromServices] IHubContext<ChatHub> hub,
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
                var delivery = await whispers.SendWithAttachmentsAsync(
                    userId.Value,
                    conversationId,
                    request.Content,
                    request.ClientNonce,
                    null,
                    request.EncryptedContent,
                    request.ReplyToMessageId,
                    cancellationToken);

                await hub.Clients.Group(RealtimeNames.UserGroup(userId.Value)).SendAsync(
                    RealtimeNames.ClientEvents.ReceiveWhisper,
                    delivery.Message,
                    cancellationToken);
                if (delivery.OtherUserId != userId.Value)
                {
                    await hub.Clients.Group(RealtimeNames.UserGroup(delivery.OtherUserId)).SendAsync(
                        RealtimeNames.ClientEvents.ReceiveWhisper,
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

        // The disappearing-message timer of a whisper: either participant
        // sets it, signed with their account identity. Every device of both
        // is told.
        group.MapPut("/{conversationId:guid}/timer", async (
            Guid conversationId,
            DisappearingTimerDto? timer,
            HttpContext context,
            [FromServices] WhisperService whispers,
            [FromServices] RealtimeRateLimiter rateLimiter,
            [FromServices] IHubContext<ChatHub> hub,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // Told to both participants like a message, so it costs like one.
            if (!rateLimiter.AllowMessage(userId.Value))
            {
                throw new ChatException(
                    "rate_limited",
                    "You are sending too fast. Wait a moment.",
                    StatusCodes.Status429TooManyRequests);
            }

            var change = await whispers.SetTimerAsync(userId.Value, conversationId, timer, cancellationToken);
            await DisappearingTimers.NotifyAsync(hub, change);
            return Results.NoContent();
        });

        // Every change of the timer, for the lines in the conversation's
        // history: the newest, oldest first, as their members signed them.
        group.MapGet("/{conversationId:guid}/timer/changes", async (
            Guid conversationId,
            HttpContext context,
            [FromServices] WhisperService whispers,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await whispers.GetTimerChangesAsync(userId.Value, conversationId, cancellationToken));
        });

        group.MapGet("/{conversationId:guid}/messages", async (
            Guid conversationId,
            DateTimeOffset? before,
            Guid? beforeId,
            DateTimeOffset? after,
            Guid? afterId,
            int? limit,
            HttpContext context,
            [FromServices] WhisperService whispers,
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
                return Results.Ok(await whispers.GetNewerAsync(
                    userId.Value,
                    conversationId,
                    newerThan,
                    afterId,
                    limit ?? limits.MessagePageSize,
                    cancellationToken));
            }

            var page = await whispers.GetMessagesAsync(
                userId.Value,
                conversationId,
                before,
                beforeId,
                limit ?? limits.MessagePageSize,
                cancellationToken);
            return Results.Ok(page);
        });

        return app;
    }
}
