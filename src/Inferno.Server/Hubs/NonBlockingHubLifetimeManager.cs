using Microsoft.AspNetCore.SignalR;

namespace Inferno.Server.Hubs;

/// <summary>
/// Sends to clients without making the caller wait for the slowest of them.
/// </summary>
/// <remarks>
/// <para>
/// The default manager writes to every connection and then awaits them all.
/// A client that has stopped reading held every broadcast until the
/// transport gave up on it (about ten seconds), and with the broadcast the
/// hub call or request that caused it: one such client could keep everybody
/// from joining a voice room, because joining announces the new member.
/// </para>
/// <para>
/// Here the writes are started as before, in order, on the caller's thread;
/// only the wait is dropped. Connections that take the message at once (all
/// healthy ones) have it when the call returns. For a slow connection the
/// writes queue up behind its write lock in the order they were started,
/// until it catches up or the transport's send timeout closes it.
/// </para>
/// <para>
/// The caller's cancellation token is not passed on: a request that has
/// ended must not take back what it already announced to the others.
/// </para>
/// </remarks>
public sealed class NonBlockingHubLifetimeManager<THub>(ILogger<DefaultHubLifetimeManager<THub>> logger)
    : DefaultHubLifetimeManager<THub>(logger)
    where THub : Hub
{
    private readonly ILogger _logger = logger;

    public override Task SendAllAsync(string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Detach(base.SendAllAsync(methodName, args, CancellationToken.None));

    public override Task SendAllExceptAsync(
        string methodName,
        object?[] args,
        IReadOnlyList<string> excludedConnectionIds,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendAllExceptAsync(methodName, args, excludedConnectionIds, CancellationToken.None));

    public override Task SendConnectionAsync(
        string connectionId,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendConnectionAsync(connectionId, methodName, args, CancellationToken.None));

    public override Task SendConnectionsAsync(
        IReadOnlyList<string> connectionIds,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendConnectionsAsync(connectionIds, methodName, args, CancellationToken.None));

    public override Task SendGroupAsync(
        string groupName,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendGroupAsync(groupName, methodName, args, CancellationToken.None));

    public override Task SendGroupsAsync(
        IReadOnlyList<string> groupNames,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendGroupsAsync(groupNames, methodName, args, CancellationToken.None));

    public override Task SendGroupExceptAsync(
        string groupName,
        string methodName,
        object?[] args,
        IReadOnlyList<string> excludedConnectionIds,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendGroupExceptAsync(groupName, methodName, args, excludedConnectionIds, CancellationToken.None));

    public override Task SendUserAsync(
        string userId,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendUserAsync(userId, methodName, args, CancellationToken.None));

    public override Task SendUsersAsync(
        IReadOnlyList<string> userIds,
        string methodName,
        object?[] args,
        CancellationToken cancellationToken = default) =>
        Detach(base.SendUsersAsync(userIds, methodName, args, CancellationToken.None));

    private Task Detach(Task send)
    {
        if (!send.IsCompletedSuccessfully)
        {
            // Still observed, so that a failed write is neither lost nor an
            // unobserved exception.
            _ = send.ContinueWith(
                static (task, state) => ((ILogger)state!).LogDebug(
                    task.Exception,
                    "A realtime message could not be written to every connection."),
                _logger,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return Task.CompletedTask;
    }
}
