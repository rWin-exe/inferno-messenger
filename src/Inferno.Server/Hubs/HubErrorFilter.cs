using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Services;

namespace Inferno.Server.Hubs;

/// <summary>
/// Normalizes every exception that escapes a hub method into a
/// <see cref="HubException"/> carrying a short, stable error code.
/// </summary>
/// <remarks>
/// The client maps those codes to localized messages (see
/// <c>Inferno.Client.Services.ErrorMessages</c>), which only works when SignalR
/// forwards the message. That requires <c>EnableDetailedErrors</c>, which would
/// otherwise also forward raw exception text — for example a SQLite or EF Core
/// failure — to remote clients. This filter is what makes enabling detailed
/// errors safe: domain exceptions keep their code, everything else collapses to
/// <c>internal_error</c>, and the original exception is still logged.
/// </remarks>
public sealed class HubErrorFilter(ILogger<HubErrorFilter> logger) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext);
        }
        catch (HubException)
        {
            throw;
        }
        catch (ChatException exception)
        {
            throw new HubException(exception.Code);
        }
        catch (VoiceException exception)
        {
            throw new HubException(exception.Code);
        }
        catch (OperationCanceledException) when (invocationContext.Context.ConnectionAborted.IsCancellationRequested)
        {
            // The client went away while its call was running; nobody waits
            // for the result, and this is no server error worth a log entry.
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Unhandled exception in hub method {Method}.",
                invocationContext.HubMethodName);
            throw new HubException("internal_error");
        }
    }

    /// <summary>
    /// The same for connecting: an exception from <c>OnConnectedAsync</c>
    /// (a busy database, say) closed the connection with its raw type and
    /// message as the close reason, because detailed errors are on.
    /// </summary>
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        try
        {
            await next(context);
        }
        catch (HubException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Unhandled exception while connecting {ConnectionId}.", context.Context.ConnectionId);
            throw new HubException("internal_error");
        }
    }
}
