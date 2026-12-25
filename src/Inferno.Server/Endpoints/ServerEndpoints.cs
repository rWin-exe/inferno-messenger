using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class ServerEndpoints
{
    public static IEndpointRouteBuilder MapServerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }))
            .AllowAnonymous()
            .WithTags("Server")
            .RequireRateLimiting("public");

        app.MapGet("/readyz", async (
            IDbContextFactory<InfernoDbContext> dbFactory,
            CancellationToken cancellationToken) =>
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                if (await db.Database.CanConnectAsync(cancellationToken))
                {
                    return Results.Ok(new { status = "ready" });
                }
            }
            catch (Exception)
            {
            }

            return Results.Json(
                new { status = "not_ready" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        })
        .AllowAnonymous()
        .WithTags("Server")
        .RequireRateLimiting("public");

        app.MapGet("/api/server/info", async (
            InfernoOptions options,
            ServerRuntime runtime,
            VoiceEndpoint voiceEndpoint,
            IDbContextFactory<InfernoDbContext> dbFactory,
            CancellationToken cancellationToken) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var setupRequired = !await db.Users.AnyAsync(cancellationToken);

            return Results.Ok(new ServerInfoDto(
                options.Name,
                InfernoInfo.Version,
                InfernoInfo.ProtocolVersion,
                setupRequired,
                !setupRequired && !options.Registration.Open,
                options.Registration.Open,
                options.Motd,
                voiceEndpoint.IsBound ? voiceEndpoint.Port : options.Voice.Port,
                options.Voice.MaxUsersPerChannel,
                runtime.StartedAt,
                options.Limits));
        })
        .AllowAnonymous()
        .WithTags("Server")
        .RequireRateLimiting("public");

        return app;
    }
}
