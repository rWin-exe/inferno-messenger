using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

/// <summary>
/// Database snapshots for administrators. Snapshots stay on the server; the
/// API lists and creates them but never serves their content.
/// </summary>
public static class BackupEndpoints
{
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin/backups")
            .RequireAuthorization(policy => policy.RequireRole(InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Administration");

        group.MapGet("", (DatabaseBackupService backups) =>
                Results.Ok(backups.List()))
            .Produces<IReadOnlyList<DatabaseBackupDto>>();

        group.MapPost("", async (
                DatabaseBackupService backups,
                ILogger<DatabaseBackupService> logger,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    return Results.Ok(await backups.CreateSnapshotAsync(cancellationToken));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The administrator learns the kind of failure, as under
                    // "Serverzustand"; paths and SQL stay in the log.
                    logger.LogError(exception, "Database snapshot taken by an administrator failed.");
                    throw new ChatException(
                        "backup_failed",
                        "The snapshot failed. " + ServerJobStatus.Describe(ServerJobStatus.Classify(exception)),
                        StatusCodes.Status500InternalServerError);
                }
            })
            // A snapshot reads the whole database; keep manual ones rare.
            .RequireRateLimiting("upload")
            .Produces<DatabaseBackupDto>();

        return app;
    }
}
