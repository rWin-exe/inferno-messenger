using Inferno.Server.Configuration;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

/// <summary>
/// What goes wrong on the server, for administrators: the state of each
/// background job (<see cref="ServerJobStatus"/>) and the facts an
/// administrator needs next to it. The apps fetch it when the server
/// administration opens and after <c>ServerStatusChanged</c>.
/// </summary>
public static class ServerStatusEndpoints
{
    public static IEndpointRouteBuilder MapServerStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/status", (
                ServerJobStatus jobs,
                ServerRuntime runtime,
                InfernoOptions options,
                TimeProvider timeProvider) =>
            {
                var snapshot = jobs.Snapshot();
                return Results.Ok(new ServerStatusDto(
                    InfernoInfo.Version,
                    runtime.StartedAt,
                    timeProvider.GetUtcNow() - runtime.StartedAt,
                    DataVolume.FreeBytes(options.DataDirectory),
                    snapshot.FirstOrDefault(job => job.Id == ServerJobIds.Backup)?.LastSuccessAt,
                    snapshot));
            })
            .RequireAuthorization(policy => policy.RequireRole(InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Administration")
            .Produces<ServerStatusDto>();

        return app;
    }
}
