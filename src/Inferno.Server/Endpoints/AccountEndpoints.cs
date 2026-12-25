using Inferno.Server.Auth;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

/// <summary>
/// The account's devices and sign-ins in one list, and its security notices
/// until they are handled.
/// </summary>
public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/account")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Account");

        group.MapGet("/devices", async (
            HttpContext context,
            AccountDeviceService devices,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await devices.ListAsync(userId, sessionId, cancellationToken));
        });

        group.MapPost("/devices/remove", async (
            RemoveAccountDeviceRequest request,
            HttpContext context,
            AccountDeviceService devices,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            await devices.RemoveAsync(userId, sessionId, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/notices", async (
            HttpContext context,
            SecurityNotifier notices,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await notices.ListAsync(userId, sessionId, cancellationToken));
        });

        group.MapDelete("/notices/{noticeId:long}", async (
            long noticeId,
            HttpContext context,
            AccountDeviceService devices,
            SecurityNotifier notices,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            // Not from a sign-in that has only the password: it would close
            // the notice about itself before the owner saw it.
            await devices.RequireConfirmedDeviceAsync(userId, sessionId, cancellationToken);
            await notices.HandleAsync(userId, noticeId, cancellationToken);
            return Results.NoContent();
        });

        return app;
    }
}
