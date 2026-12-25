using Microsoft.AspNetCore.Mvc;
using Inferno.Server.Auth;
using Inferno.Server.Services;

namespace Inferno.Server.Endpoints;

public static class ContactEndpoints
{
    public static IEndpointRouteBuilder MapContactEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/contacts")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Contacts");

        group.MapGet("", async (
            HttpContext context,
            [FromServices] ContactService contacts,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(await contacts.ListAsync(userId.Value, cancellationToken));
        });

        group.MapPut("/{contactId:guid}", async (
            Guid contactId,
            HttpContext context,
            [FromServices] ContactService contacts,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(await contacts.AddAsync(userId.Value, contactId, cancellationToken));
        });

        group.MapDelete("/{contactId:guid}", async (
            Guid contactId,
            HttpContext context,
            [FromServices] ContactService contacts,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await contacts.RemoveAsync(userId.Value, contactId, cancellationToken);
            return Results.NoContent();
        });

        return app;
    }
}
