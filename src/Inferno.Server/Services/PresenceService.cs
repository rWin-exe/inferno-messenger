using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Who is online, with which voice state.
/// </summary>
/// <remarks>
/// A member whose last connection breaks (as opposed to being closed) stays
/// listed for <paramref name="offlineGrace"/>: clients reconnect on their
/// own within seconds, and every such flicker used to be an offline and an
/// online broadcast to all clients, plus the member vanishing from and
/// reappearing in every list. <see cref="CollectExpired"/> hands out those
/// who did not come back.
/// </remarks>
public sealed class PresenceService(
    InfernoLimits? limits = null,
    TimeProvider? clock = null,
    TimeSpan? offlineGrace = null)
{
    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _offlineGrace = offlineGrace ?? TimeSpan.Zero;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, OnlineUser> _users = [];
    private readonly Dictionary<string, Guid> _connections = [];

    public PresenceConnectResult Connect(User user, string connectionId)
    {
        lock (_gate)
        {
            if (_connections.ContainsKey(connectionId))
            {
                return new PresenceConnectResult(null, false, false);
            }

            var returning = false;
            if (!_users.TryGetValue(user.Id, out var state))
            {
                state = new OnlineUser(user, _clock.GetUtcNow());
                _users[user.Id] = state;
            }
            else
            {
                // Back within the grace period and unchanged: nobody saw the
                // member leave, so nobody is told that they arrived.
                returning = state.Connections == 0 &&
                            string.Equals(state.DisplayName, user.DisplayName, StringComparison.Ordinal) &&
                            string.Equals(state.Accent, user.Accent, StringComparison.Ordinal) &&
                            string.Equals(state.Role, user.Role, StringComparison.Ordinal) &&
                            string.Equals(state.Status, user.Status, StringComparison.Ordinal);
                state.DisplayName = user.DisplayName;
                state.Accent = user.Accent;
                state.Role = user.Role;
                state.Status = user.Status;
                state.MutedUntil = user.MutedUntil;
            }

            if (state.Connections >= _limits.MaxConnectionsPerUser)
            {
                return new PresenceConnectResult(null, false, true);
            }

            state.Connections++;
            state.OfflineAtTimestamp = null;
            _connections[connectionId] = user.Id;

            return new PresenceConnectResult(
                state.ToDto(),
                state.Connections == 1 && !returning,
                false);
        }
    }

    /// <param name="closed">
    /// The connection was closed on purpose (the client signed out or quit,
    /// the server closed it): the member is offline at once. Otherwise it
    /// broke, and the member stays listed for the grace period.
    /// </param>
    public PresenceDisconnectResult Disconnect(string connectionId, bool closed = true)
    {
        lock (_gate)
        {
            if (!_connections.Remove(connectionId, out var userId) ||
                !_users.TryGetValue(userId, out var state))
            {
                return PresenceDisconnectResult.None;
            }

            state.Connections--;
            var lostVoice = state.Voice is { } voice &&
                            string.Equals(voice.ConnectionId, connectionId, StringComparison.Ordinal);
            if (lostVoice)
            {
                state.Voice = null;
            }

            if (state.Connections <= 0)
            {
                state.Connections = 0;
                if (closed || _offlineGrace <= TimeSpan.Zero)
                {
                    _users.Remove(userId);
                    return new PresenceDisconnectResult(userId, true, lostVoice, null);
                }

                state.OfflineAtTimestamp = _clock.GetTimestamp();
            }

            return new PresenceDisconnectResult(userId, false, lostVoice, state.ToDto());
        }
    }

    /// <summary>
    /// Removes the members whose last connection broke longer ago than the
    /// grace period and returns them; the caller tells the clients.
    /// </summary>
    public IReadOnlyList<Guid> CollectExpired()
    {
        lock (_gate)
        {
            List<Guid>? expired = null;
            var now = _clock.GetTimestamp();
            foreach (var (userId, state) in _users)
            {
                if (state.Connections == 0 &&
                    state.OfflineAtTimestamp is { } since &&
                    _clock.GetElapsedTime(since, now) >= _offlineGrace)
                {
                    (expired ??= []).Add(userId);
                }
            }

            if (expired is null)
            {
                return [];
            }

            foreach (var userId in expired)
            {
                _users.Remove(userId);
            }

            return expired;
        }
    }

    public bool SetVoice(
        Guid userId,
        string connectionId,
        Guid channelId,
        bool selfMuted,
        bool selfDeafened)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state))
            {
                return false;
            }

            // Nobody has the key of an encrypted call on joining.
            state.Voice = new VoiceState(connectionId, channelId, selfMuted, selfDeafened, KeyMissing: true);
            return true;
        }
    }

    /// <param name="keyMissing">
    /// The member's client holds no key of the call: it hears nothing and
    /// nobody hears it. Shown to everyone in the room with the member's name.
    /// </param>
    public PresenceUserDto? UpdateVoiceState(
        Guid userId,
        string connectionId,
        bool selfMuted,
        bool selfDeafened,
        bool keyMissing)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state) ||
                state.Voice is not { } voice ||
                !string.Equals(voice.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                return null;
            }

            if (voice.SelfMuted == selfMuted && voice.SelfDeafened == selfDeafened && voice.KeyMissing == keyMissing)
            {
                return null;
            }

            state.Voice = voice with { SelfMuted = selfMuted, SelfDeafened = selfDeafened, KeyMissing = keyMissing };
            return state.ToDto();
        }
    }

    /// <summary>
    /// Clears the user's voice presence. Returns the new state only when
    /// something changed, so callers broadcast real transitions and a client
    /// cannot fan out redundant presence events by repeating LeaveVoice.
    /// </summary>
    public PresenceUserDto? ClearVoice(Guid userId, string? connectionId = null)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state) || state.Voice is null)
            {
                return null;
            }

            if (connectionId is not null &&
                !string.Equals(state.Voice.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                return null;
            }

            state.Voice = null;
            return state.ToDto();
        }
    }

    public PresenceUserDto? UpdateStatus(Guid userId, string status)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state))
            {
                return null;
            }

            if (string.Equals(state.Status, status, StringComparison.Ordinal))
            {
                return null;
            }

            state.Status = status;
            return state.ToDto();
        }
    }

    public PresenceUserDto? UpdateRole(Guid userId, string role)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state))
            {
                return null;
            }

            state.Role = role;
            return state.ToDto();
        }
    }

    /// <summary>
    /// Applies a profile edit. Returns the new state only when the display
    /// name or the status actually changed, so callers broadcast real
    /// transitions.
    /// </summary>
    public PresenceUserDto? UpdateProfile(Guid userId, string displayName, string status)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var state))
            {
                return null;
            }

            // A rename alone must be published too: other clients show the
            // display name from presence.
            if (string.Equals(state.DisplayName, displayName, StringComparison.Ordinal) &&
                string.Equals(state.Status, status, StringComparison.Ordinal))
            {
                return null;
            }

            state.DisplayName = displayName;
            state.Status = status;
            return state.ToDto();
        }
    }

    public bool IsOnline(Guid userId)
    {
        lock (_gate)
        {
            return _users.ContainsKey(userId);
        }
    }

    /// <summary>
    /// Whether a moderator's mute is in force for an online member, from
    /// memory: asked for every typing notice, which must not cost a database
    /// read each. Moderation keeps it current through <see cref="SetMutedUntil"/>.
    /// </summary>
    public bool IsMuted(Guid userId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _users.TryGetValue(userId, out var state) && state.MutedUntil > now;
        }
    }

    public void SetMutedUntil(Guid userId, DateTimeOffset? mutedUntil)
    {
        lock (_gate)
        {
            if (_users.TryGetValue(userId, out var state))
            {
                state.MutedUntil = mutedUntil;
            }
        }
    }

    public bool IsDeafened(Guid userId)
    {
        lock (_gate)
        {
            return _users.TryGetValue(userId, out var state) && state.Voice?.SelfDeafened == true;
        }
    }

    public PresenceUserDto? Get(Guid userId)
    {
        lock (_gate)
        {
            return _users.TryGetValue(userId, out var state) ? state.ToDto() : null;
        }
    }

    public IReadOnlyList<PresenceUserDto> Snapshot()
    {
        lock (_gate)
        {
            return _users.Values
                .Select(x => x.ToDto())
                .OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    public int OnlineCount
    {
        get
        {
            lock (_gate)
            {
                return _users.Count;
            }
        }
    }

    private sealed class OnlineUser(User user, DateTimeOffset onlineSince)
    {
        public Guid Id { get; } = user.Id;
        public string DisplayName { get; set; } = user.DisplayName;
        public string Accent { get; set; } = user.Accent;
        public string Role { get; set; } = user.Role;
        public string Status { get; set; } = user.Status;
        public string Username { get; } = user.Username;
        public DateTimeOffset? MutedUntil { get; set; } = user.MutedUntil;
        public DateTimeOffset OnlineSince { get; } = onlineSince;
        public int Connections { get; set; }

        /// <summary>Monotonic time at which the last connection broke; null while connected.</summary>
        public long? OfflineAtTimestamp { get; set; }
        public VoiceState? Voice { get; set; }

        public PresenceUserDto ToDto() => new(
            Id,
            Username,
            DisplayName,
            Role,
            Accent,
            Status,
            Voice?.ChannelId,
            Voice?.SelfMuted ?? false,
            Voice?.SelfDeafened ?? false,
            Voice?.KeyMissing ?? false,
            OnlineSince);
    }

    private sealed record VoiceState(
        string ConnectionId,
        Guid ChannelId,
        bool SelfMuted,
        bool SelfDeafened,
        bool KeyMissing);
}

public sealed record PresenceConnectResult(
    PresenceUserDto? User,
    bool BecameOnline,
    bool TooManyConnections);

public sealed record PresenceDisconnectResult(
    Guid? UserId,
    bool WentOffline,
    bool LostVoice,
    PresenceUserDto? User)
{
    public static PresenceDisconnectResult None { get; } = new(null, false, false, null);
}
