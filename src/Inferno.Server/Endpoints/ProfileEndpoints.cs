using Microsoft.AspNetCore.Mvc;
using Inferno.Server.Auth;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class ProfileEndpoints
{
    public static IEndpointRouteBuilder MapProfileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/me")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Profile");

        group.MapGet("", async (
            HttpContext context,
            UserService users,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var user = await users.GetAsync(userId.Value, cancellationToken);
            return user is null ? Results.NotFound() : Results.Ok(user);
        });

        group.MapPatch("", async (
            UpdateProfileRequest request,
            HttpContext context,
            UserService users,
            PresenceService presence,
            PresenceNotifier presenceNotifier,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var user = await users.UpdateProfileAsync(userId.Value, request, cancellationToken);
            var state = presence.UpdateProfile(userId.Value, user.DisplayName, user.Status);
            if (state is not null)
            {
                await presenceNotifier.PublishAsync(state, cancellationToken);
            }

            return Results.Ok(user);
        });

        group.MapPost("/password", async (
            ChangePasswordRequest request,
            HttpContext context,
            [FromServices] AuthService auth,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await auth.ChangePasswordAsync(userId, sessionId, request, cancellationToken));
        })
        .RequireRateLimiting("auth");

        group.MapPost("/sessions/revoke", async (
            SignOutOtherSessionsRequest request,
            HttpContext context,
            [FromServices] AuthService auth,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await auth.SignOutOtherSessionsAsync(userId, sessionId, request, cancellationToken));
        })
        .RequireRateLimiting("auth");

        group.MapPost("/2fa/setup", async (
            TwoFactorSetupRequest request,
            HttpContext context,
            [FromServices] TwoFactorService twoFactor,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await twoFactor.SetupAsync(userId.Value, request.Password, cancellationToken));
        })
        .RequireRateLimiting("auth");

        group.MapPost("/2fa/enable", async (
            EnableTwoFactorRequest request,
            HttpContext context,
            [FromServices] TwoFactorService twoFactor,
            [FromServices] SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var codes = await twoFactor.EnableAsync(userId.Value, request.Code, cancellationToken);
            // On again: a notice that it was turned off asks nothing any more.
            await security.ResolveAsync(userId.Value, SecurityNoticeKinds.TwoFactorDisabled);
            await security.NotifyAsync(
                userId.Value,
                SecurityNoticeKinds.TwoFactorEnabled,
                actorSessionId: context.User.SessionId);
            return Results.Ok(new EnableTwoFactorResponse(codes));
        })
        .RequireRateLimiting("auth");

        group.MapPost("/2fa/disable", async (
            DisableTwoFactorRequest request,
            HttpContext context,
            [FromServices] TwoFactorService twoFactor,
            [FromServices] SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await twoFactor.DisableAsync(userId.Value, request.Password, request.Code, cancellationToken);
            await security.NotifyAsync(
                userId.Value,
                SecurityNoticeKinds.TwoFactorDisabled,
                actorSessionId: context.User.SessionId);
            return Results.NoContent();
        })
        .RequireRateLimiting("auth");

        return app;
    }
}
