using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace Inferno.Server.Services;

/// <summary>
/// Tracks the live SignalR connections per user and session so that
/// moderation and the end of a session can close them. The checks in
/// <c>ChatHub.OnConnectedAsync</c> and in JWT validation only run when a
/// connection or request starts; without this registry a banned user's open
/// WebSocket, or that of a device removed from the account, would keep
/// receiving room traffic until it dropped on its own.
/// <para>
/// It also knows until when each connection is authenticated: the expiry of
/// the access token it was opened with, or of the one the client last
/// renewed it with. A connection is not a session of its own; without this
/// it outlived its token for as long as the socket stayed open.
/// </para>
/// </summary>
public sealed class HubConnectionRegistry
{
    private readonly ConcurrentDictionary<string, Entry> _connections = new(StringComparer.Ordinal);

    /// <param name="sessionId">The session of the token the connection was opened with.</param>
    /// <param name="authenticatedUntil">Expiry of the token the connection was opened with; null = not tracked.</param>
    public void Register(Guid userId, Guid sessionId, HubCallerContext context, DateTimeOffset? authenticatedUntil = null) =>
        _connections[context.ConnectionId] = new Entry(userId, sessionId, context, authenticatedUntil);

    /// <summary>
    /// Extends a connection's authentication to the expiry of a newer token
    /// of the same session. A token of another session, even of the same
    /// account, does not: the connection ends with the session it was
    /// opened in.
    /// </summary>
    public bool Renew(string connectionId, Guid userId, Guid sessionId, DateTimeOffset authenticatedUntil)
    {
        while (_connections.TryGetValue(connectionId, out var entry))
        {
            if (entry.UserId != userId || entry.SessionId != sessionId)
            {
                return false;
            }

            // Never shortened: an older token sent late must not cut the connection.
            if (entry.AuthenticatedUntil is { } current && current >= authenticatedUntil)
            {
                return true;
            }

            if (_connections.TryUpdate(connectionId, entry with { AuthenticatedUntil = authenticatedUntil }, entry))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Until when the connection is authenticated, or null when unknown or not tracked.</summary>
    public DateTimeOffset? AuthenticatedUntil(string connectionId) =>
        _connections.TryGetValue(connectionId, out var entry) ? entry.AuthenticatedUntil : null;

    /// <summary>Aborts every connection whose authentication ended before <paramref name="deadline"/>.</summary>
    public int AbortExpired(DateTimeOffset deadline)
    {
        var aborted = 0;
        foreach (var pair in _connections)
        {
            if (pair.Value.AuthenticatedUntil is not { } until || until >= deadline)
            {
                continue;
            }

            if (_connections.TryRemove(pair))
            {
                pair.Value.Context.Abort();
                aborted++;
            }
        }

        return aborted;
    }

    public void Unregister(string connectionId) =>
        _connections.TryRemove(connectionId, out _);

    public int CountForUser(Guid userId) =>
        _connections.Values.Count(entry => entry.UserId == userId);

    public IReadOnlyList<string> ConnectionIdsFor(IReadOnlyCollection<Guid> userIds)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        var wanted = userIds as ISet<Guid> ?? userIds.ToHashSet();
        return _connections
            .Where(pair => wanted.Contains(pair.Value.UserId))
            .Select(pair => pair.Key)
            .ToArray();
    }

    /// <summary>
    /// Aborts every live connection of <paramref name="userId"/>, except
    /// those of <paramref name="exceptSessionId"/> when given (the caller's
    /// own, which stays signed in).
    /// </summary>
    public int AbortUser(Guid userId, Guid? exceptSessionId = null) =>
        Abort(entry => entry.UserId == userId && entry.SessionId != exceptSessionId);

    /// <summary>Aborts every live connection opened in <paramref name="sessionId"/>.</summary>
    public int AbortSession(Guid sessionId) => Abort(entry => entry.SessionId == sessionId);

    /// <summary>
    /// Removed by key, not by value: a renewal changes the entry, and one
    /// that raced the abort must not keep the connection alive. Account and
    /// session of a connection never change.
    /// </summary>
    private int Abort(Func<Entry, bool> matches)
    {
        var aborted = 0;
        foreach (var pair in _connections)
        {
            if (matches(pair.Value) && _connections.TryRemove(pair.Key, out var entry))
            {
                entry.Context.Abort();
                aborted++;
            }
        }

        return aborted;
    }

    private sealed record Entry(Guid UserId, Guid SessionId, HubCallerContext Context, DateTimeOffset? AuthenticatedUntil);
}
