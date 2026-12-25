using Microsoft.AspNetCore.Mvc;
using Inferno.Server.Auth;
using Inferno.Server.Services;

namespace Inferno.Server.Security;

public sealed class ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (AuthException exception)
        {
            await WriteProblemAsync(context, exception.StatusCode, exception.Code, exception.Message);
        }
        catch (ChatException exception)
        {
            await WriteProblemAsync(context, exception.StatusCode, exception.Code, exception.Message);
        }
        catch (VoiceException exception)
        {
            await WriteProblemAsync(context, StatusCodes.Status409Conflict, exception.Code, exception.Message);
        }
        catch (BadHttpRequestException exception)
        {
            // Malformed or oversized request bodies (e.g. an upload above the
            // limit) are the caller's fault, not a server error worth an
            // error-level log entry and a 500.
            var payloadTooLarge = exception.StatusCode == StatusCodes.Status413PayloadTooLarge;
            await WriteProblemAsync(
                context,
                exception.StatusCode,
                payloadTooLarge ? "payload_too_large" : "bad_request",
                payloadTooLarge ? "The request body is too large." : "The request could not be read.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unhandled API error for {Method} {Path}.", context.Request.Method, context.Request.Path);
            await WriteProblemAsync(
                context,
                StatusCodes.Status500InternalServerError,
                "internal_error",
                "An unexpected error occurred.");
        }
    }

    private static async Task WriteProblemAsync(HttpContext context, int status, string code, string detail)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";

        var problem = new ProblemDetails
        {
            Status = status,
            Title = status >= 500 ? "Server error" : "Request failed",
            Detail = detail,
            Instance = context.Request.Path
        };
        problem.Extensions["code"] = code;

        await context.Response.WriteAsJsonAsync(problem);
    }
}

public static class SecurityHeaders
{
    public static IApplicationBuilder UseInfernoSecurityHeaders(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            // When the response starts, not now: the error handler clears
            // the response before it writes a problem document, and every
            // 401, 403, 429 and 500 it produced went out without them.
            context.Response.OnStarting(static state =>
            {
                // TryAdd: an endpoint that set one of them keeps its value.
                var headers = ((HttpResponse)state).Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Referrer-Policy", "no-referrer");
                headers.TryAdd("Permissions-Policy", "camera=(), geolocation=(), microphone=(), display-capture=()");
                headers.TryAdd("Cross-Origin-Opener-Policy", "same-origin");
                headers.TryAdd("Cross-Origin-Resource-Policy", "same-origin");
                headers.TryAdd("Cache-Control", "no-store");
                return Task.CompletedTask;
            }, context.Response);
            await next();
        });
    }
}
