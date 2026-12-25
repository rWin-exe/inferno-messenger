using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Auth;
using Inferno.Server.Hubs;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Endpoints;

/// <summary>The account's vault (see <c>VaultService</c>) and the password check that guards showing the recovery key.</summary>
public static class VaultEndpoints
{
    public static IEndpointRouteBuilder MapVaultEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/e2ee/vault")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("E2EE");

        group.MapPut("/entries", async (PutVaultEntriesRequest request, HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            await vault.PutEntriesAsync(userId, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/entries/query", async (VaultEntryQueryRequest request, HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
            context.User.UserId is { } userId
                ? Results.Ok(await vault.QueryEntriesAsync(userId, request, cancellationToken))
                : Results.Unauthorized());

        group.MapGet("/keys", async (Guid deviceId, HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
            context.User.UserId is { } userId
                ? Results.Ok(await vault.GetKeysAsync(userId, deviceId, cancellationToken))
                : Results.Unauthorized());

        group.MapGet("/keys/current", async (HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var (version, devices) = await vault.CurrentKeyAsync(userId, cancellationToken);
            return Results.Ok(new VaultKeyStateDto(version, devices));
        });

        group.MapPut("/keys", async (
            PutVaultKeyRequest request,
            HttpContext context,
            VaultService vault,
            IHubContext<ChatHub> hub,
            ILogger<VaultService> logger,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            // A new version comes with a new revision of the recovery key's record.
            if (await vault.PutKeyAsync(userId, request, cancellationToken) is { } record)
            {
                await NotifyRecordChangedAsync(hub, logger, userId, record);
            }

            return Results.NoContent();
        });

        group.MapGet("/records/{kind}", async (string kind, HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            return await vault.GetRecordAsync(userId, kind, cancellationToken) is { } record
                ? Results.Ok(record)
                : Results.NoContent();
        });

        group.MapPut("/records/{kind}", async (
            string kind,
            PutVaultRecordRequest request,
            HttpContext context,
            VaultService vault,
            IHubContext<ChatHub> hub,
            ILogger<VaultService> logger,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var stored = await vault.PutRecordAsync(userId, kind, request, cancellationToken);
            await NotifyRecordChangedAsync(hub, logger, userId, stored);
            return Results.Ok(stored);
        });

        group.MapGet("/recovery", async (HttpContext context, VaultService vault, CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            return await vault.GetRecoveryAsync(userId, cancellationToken) is { } envelope
                ? Results.Ok(envelope)
                : Results.NoContent();
        })
        .RequireRateLimiting("auth");

        app.MapPost("/api/account/password-check", async (
                PasswordCheckRequest request,
                HttpContext context,
                [FromServices] AuthService auth,
                CancellationToken cancellationToken) =>
            {
                if (context.User.UserId is not { } userId)
                {
                    return Results.Unauthorized();
                }

                await auth.VerifyCurrentPasswordAsync(userId, request.CurrentPassword, cancellationToken);
                return Results.NoContent();
            })
            .RequireAuthorization()
            .RequireRateLimiting("auth")
            .WithTags("Account");

        return app;
    }

    /// <summary>
    /// Tells the account's devices that a record has a new revision, so that
    /// they read it at once. Best effort: the record is stored, and a device
    /// that misses this reads it at its next start or reconnect.
    /// </summary>
    private static async Task NotifyRecordChangedAsync(IHubContext<ChatHub> hub, ILogger logger, Guid userId, VaultRecordDto record)
    {
        try
        {
            await hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                RealtimeNames.ClientEvents.VaultRecordChanged,
                new VaultRecordChangedDto(record.Kind, record.Revision),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The change of a vault record of {UserId} could not be sent.", userId);
        }
    }
}
