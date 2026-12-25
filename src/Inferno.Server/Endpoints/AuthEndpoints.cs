using Inferno.Server.Auth;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth")
            .WithTags("Authentication")
            .RequireRateLimiting("auth");

        group.MapPost("/register", async (
            RegisterRequest request,
            AuthService auth,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            var response = await auth.RegisterAsync(request, ClientNameOf(context), cancellationToken);
            return Results.Ok(response);
        }).AllowAnonymous();

        group.MapPost("/login", async (
            LoginRequest request,
            AuthService auth,
            SecurityNotifier security,
            TrustedProxies proxies,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            var clientName = ClientNameOf(context);
            var response = await auth.LoginAsync(request, proxies.ClientKey(context), clientName, cancellationToken);
            // The user's other devices learn about the sign-in, now or when
            // they connect next; the new one does not show its own. The
            // session exists at this point: a caller that hung up must not
            // skip the notice.
            await security.NotifyAsync(
                response.User.Id,
                SecurityNoticeKinds.SignedIn,
                clientName,
                response.SessionId,
                response.SessionId);
            return Results.Ok(response);
        }).AllowAnonymous();

        group.MapPost("/refresh", async (
            RefreshRequest request,
            AuthService auth,
            CancellationToken cancellationToken) =>
        {
            var response = await auth.RefreshAsync(request, cancellationToken);
            return Results.Ok(response);
        }).AllowAnonymous();

        group.MapPost("/logout", async (
            LogoutRequest request,
            AuthService auth,
            CancellationToken cancellationToken) =>
        {
            await auth.LogoutAsync(request, cancellationToken);
            return Results.NoContent();
        }).AllowAnonymous();

        return app;
    }

    /// <summary>The program that signs in, as the device list and the sign-in notice name it.</summary>
    internal static string ClientNameOf(HttpContext context) =>
        ClientNames.FromUserAgent(context.Request.Headers.UserAgent.ToString());
}
