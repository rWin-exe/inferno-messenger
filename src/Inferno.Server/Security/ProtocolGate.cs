using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Inferno.Shared;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Security;

/// <summary>
/// Refuses every API and hub request that does not carry this server's
/// protocol number (<see cref="InfernoInfo.ProtocolHeader"/>). Server and app
/// speak exactly one protocol; there is no negotiation and no fallback, so a
/// mismatch is stated once and clearly instead of surfacing later as an
/// unreadable message or a missing feature. Only <c>/api/server/info</c> is
/// open, because that is where an app learns which protocol the server
/// speaks.
/// </summary>
public static class ProtocolGate
{
    public const string MismatchCode = "protocol_mismatch";

    private static readonly string Expected =
        InfernoInfo.ProtocolVersion.ToString(CultureInfo.InvariantCulture);

    public static IApplicationBuilder UseProtocolGate(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!Applies(context.Request.Path) ||
                string.Equals(context.Request.Headers[InfernoInfo.ProtocolHeader].ToString(), Expected, StringComparison.Ordinal))
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/problem+json";
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Request failed",
                Detail = $"This server speaks Inferno protocol {Expected} (Inferno {InfernoInfo.Version}). Update the app or the server so both match.",
                Instance = context.Request.Path
            };
            problem.Extensions["code"] = MismatchCode;
            problem.Extensions["serverProtocol"] = InfernoInfo.ProtocolVersion;
            problem.Extensions["serverVersion"] = InfernoInfo.Version;
            await context.Response.WriteAsJsonAsync(problem, context.RequestAborted);
        });

    internal static bool Applies(PathString path) =>
        (path.StartsWithSegments("/api") || path.StartsWithSegments(RealtimeNames.HubPath)) &&
        !path.StartsWithSegments("/api/server/info");
}
