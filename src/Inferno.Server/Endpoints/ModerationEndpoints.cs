using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class ModerationEndpoints
{
    public static IEndpointRouteBuilder MapModerationEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/users")
            .RequireAuthorization(policy => policy.RequireRole(Inferno.Shared.InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Moderation");

        admin.MapPatch("/{userId:guid}/role", async (
            Guid userId,
            SetRoleRequest request,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var result = await moderation.SetRoleAsync(actorId.Value, userId, request.Role, cancellationToken);
            return Results.Ok(result);
        });

        admin.MapPost("/{userId:guid}/ban", async (
            Guid userId,
            ModerationActionRequest? request,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var result = await moderation.SetBannedAsync(actorId.Value, userId, true, request?.Reason, cancellationToken);
            return Results.Ok(result);
        });

        admin.MapPost("/{userId:guid}/password-reset", async (
            Guid userId,
            ResetPasswordRequest? request,
            HttpContext context,
            [FromServices] ModerationService moderation,
            [FromServices] AuthService auth,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var temporary = await moderation.ResetPasswordAsync(
                actorId.Value,
                userId,
                request?.ResetTwoFactor ?? false,
                auth,
                cancellationToken);
            return Results.Ok(new ResetPasswordResponse(temporary));
        })
        .RequireRateLimiting("auth");

        admin.MapDelete("/{userId:guid}/ban", async (
            Guid userId,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var result = await moderation.SetBannedAsync(actorId.Value, userId, false, null, cancellationToken);
            return Results.Ok(result);
        });

        var logs = app.MapGroup("/api/admin/moderation-log")
            .RequireAuthorization(policy => policy.RequireRole(Inferno.Shared.InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Moderation");

        logs.MapGet("", async (
            int? limit,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
            Results.Ok(await moderation.GetLogAsync(limit ?? 100, cancellationToken)));

        var moderationGroup = app.MapGroup("/api/moderation/users")
            .RequireAuthorization("moderator")
            .RequireRateLimiting("public")
            .WithTags("Moderation");

        moderationGroup.MapGet("", async (
            [FromServices] UserService users,
            [FromServices] PresenceService presence,
            CancellationToken cancellationToken) =>
            Results.Ok(await users.GetAdminUsersAsync(presence, cancellationToken)));

        var moderation = app.MapGroup("/api/moderation")
            .RequireAuthorization("moderator")
            .RequireRateLimiting("public")
            .WithTags("Moderation");

        moderation.MapGet("/stats", async (
            HttpContext context,
            [FromServices] PresenceService presence,
            [FromServices] VoiceSessionManager voiceSessions,
            [FromServices] VoiceRelayStats voiceRelay,
            [FromServices] IDbContextFactory<Inferno.Server.Data.InfernoDbContext> dbFactory,
            [FromServices] ServerRuntime runtime,
            [FromServices] TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var rooms = await db.Channels.CountAsync(cancellationToken);
            return Results.Ok(new ServerStatsDto(
                presence.OnlineCount,
                rooms,
                voiceSessions.Count,
                timeProvider.GetUtcNow() - runtime.StartedAt,
                // Operating figures of the server are the administrator's
                // business; moderators get what they need to moderate.
                Inferno.Shared.InfernoRoles.IsAdmin(context.User.Role) ? voiceRelay.Snapshot() : null));
        });

        moderationGroup.MapPost("/{userId:guid}/mute", async (
            Guid userId,
            ModerationActionRequest? request,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var minutes = request?.DurationMinutes ?? 30;
            var result = await moderation.MuteAsync(actorId.Value, userId, minutes, request?.Reason, cancellationToken);
            return Results.Ok(result);
        });

        moderationGroup.MapDelete("/{userId:guid}/mute", async (
            Guid userId,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            var result = await moderation.UnmuteAsync(actorId.Value, userId, cancellationToken);
            return Results.Ok(result);
        });

        moderationGroup.MapPost("/{userId:guid}/kick", async (
            Guid userId,
            ModerationActionRequest? request,
            HttpContext context,
            [FromServices] ModerationService moderation,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            await moderation.KickAsync(actorId.Value, userId, request?.Reason, cancellationToken);
            return Results.NoContent();
        });

        return app;
    }
}
