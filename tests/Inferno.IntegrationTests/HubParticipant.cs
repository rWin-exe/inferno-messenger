using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Inferno.IntegrationTests;

/// <summary>
/// A connected SignalR client. Event handlers are registered through
/// <see cref="Expect{T}"/> before <see cref="StartAsync"/> so that events the
/// server pushes during the handshake (presence snapshot) cannot be missed.
/// </summary>
internal sealed class HubParticipant : IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly List<IDisposable> _subscriptions = [];

    public HubParticipant(
        InfernoServerFactory factory,
        string accessToken,
        HttpTransportType transports = HttpTransportType.WebSockets | HttpTransportType.LongPolling) =>
        _connection = factory.CreateHubConnection(accessToken, transports);

    /// <summary>Completes on the first event that matches, so tests can await it.</summary>
    public TaskCompletionSource<T> Expect<T>(string eventName, Func<T, bool>? predicate = null)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _subscriptions.Add(_connection.On<T>(eventName, payload =>
        {
            if (predicate is null || predicate(payload))
            {
                source.TrySetResult(payload);
            }
        }));
        return source;
    }

    /// <summary>Completes when the server (or transport) closes the connection.</summary>
    public TaskCompletionSource<Exception?> ExpectClosed()
    {
        var source = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.Closed += exception =>
        {
            source.TrySetResult(exception);
            return Task.CompletedTask;
        };
        return source;
    }

    /// <summary>
    /// Connects and waits until the server has registered the connection
    /// (its presence snapshot), or closed it. The handshake alone completes
    /// earlier: an event raised right after it could miss this connection.
    /// </summary>
    public async Task StartAsync()
    {
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var snapshot = _connection.On<Inferno.Shared.Contracts.PresenceSnapshotDto>(
            Inferno.Shared.Realtime.RealtimeNames.ClientEvents.PresenceSnapshot,
            _ => registered.TrySetResult());
        Func<Exception?, Task> closed = _ =>
        {
            registered.TrySetResult();
            return Task.CompletedTask;
        };
        _connection.Closed += closed;
        try
        {
            await _connection.StartAsync();
            await registered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _connection.Closed -= closed;
        }
    }

    public string? ConnectionId => _connection.ConnectionId;

    public HubConnectionState State => _connection.State;

    public Task SendAsync(string method, params object?[] args) =>
        _connection.InvokeCoreAsync(method, args);

    public async Task<T> InvokeAsync<T>(string method, params object?[] args)
    {
        var result = await _connection.InvokeCoreAsync<T>(method, args);
        if (result is null)
        {
            throw new InvalidOperationException($"{method} returned no value.");
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        await _connection.DisposeAsync();
    }
}
