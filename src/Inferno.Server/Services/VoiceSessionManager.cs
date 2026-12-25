using System.Net;
using System.Security.Cryptography;
using Inferno.Shared.Voice;

namespace Inferno.Server.Services;

public sealed class VoiceSession
{
    /// <summary>Packets per second a client may send (bucket size and refill rate).</summary>
    internal const int PacketsPerSecond = 100;

    private readonly Lock _rateGate = new();
    private double _tokens = PacketsPerSecond;
    private long _lastRefillTimestamp;
    private bool _refilled;

    public required Guid SessionId { get; init; }

    /// <summary>The session's number in every datagram of the client (random, unique among open sessions).</summary>
    public required uint Number { get; init; }

    /// <summary>
    /// The member's number in the room, carried by the audio the relay hands
    /// on (<c>VoicePeerDto.Index</c>; 1 and up, the smallest free one).
    /// </summary>
    public required ushort Index { get; init; }

    public required Guid UserId { get; init; }
    public required Guid ChannelId { get; init; }
    public required string ConnectionId { get; init; }
    public required byte[] Key { get; init; }

    /// <summary>MAC keys of the two directions, derived from <see cref="Key"/> once.</summary>
    public byte[] ClientToRelayKey => (_keys ??= VoiceProtocol.DeriveKeys(Key)).ClientToRelay;

    public byte[] RelayToClientKey => (_keys ??= VoiceProtocol.DeriveKeys(Key)).RelayToClient;

    private (byte[] ClientToRelay, byte[] RelayToClient)? _keys;

    public required DateTimeOffset CreatedAt { get; init; }
    public VoiceReplayWindow Replay { get; } = new();
    public long OutboundSequence;

    /// <summary>Accepted Hello and Keep-Alive packets of this client.</summary>
    public long ControlPackets;

    /// <summary>
    /// Where the relay sends this session's audio: the address that has
    /// proven it receives the relay's packets (see <see cref="VoicePathValidator"/>).
    /// Like the three fields below, only the relay loop touches it.
    /// </summary>
    public SocketAddress? Endpoint { get; internal set; }

    internal SocketAddress? PendingEndpoint;
    internal ulong PendingChallenge;
    internal long LastAudioChallengeTimestamp;

    /// <summary>
    /// Monotonic timestamp (<see cref="TimeProvider.GetTimestamp"/>) of the
    /// last packet. With wall-clock time, a forward step of the system clock
    /// made every session look stale and the sweep dropped them all.
    /// </summary>
    public long LastSeenTimestamp { get; set; }

    /// <summary>
    /// Token bucket over a monotonic clock. With wall-clock time a step of
    /// the system clock backwards made the elapsed time negative, so the
    /// bucket never refilled and every speaker went silent.
    /// </summary>
    public bool AllowPacket(TimeProvider clock)
    {
        var now = clock.GetTimestamp();
        lock (_rateGate)
        {
            if (!_refilled)
            {
                _lastRefillTimestamp = now;
                _refilled = true;
            }

            var elapsedSeconds = clock.GetElapsedTime(_lastRefillTimestamp, now).TotalSeconds;
            if (elapsedSeconds > 0)
            {
                _tokens = Math.Min(PacketsPerSecond, _tokens + elapsedSeconds * PacketsPerSecond);
                _lastRefillTimestamp = now;
            }

            if (_tokens < 1)
            {
                return false;
            }

            _tokens -= 1;
            return true;
        }
    }
}

public sealed class VoiceException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed class VoiceSessionManager(ILogger<VoiceSessionManager> logger, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, VoiceSession> _byNumber = [];
    private readonly Dictionary<Guid, VoiceSession> _byUser = [];

    /// <summary>
    /// The sessions of each channel as arrays that are replaced, never
    /// changed, when someone joins or leaves. The relay reads one per audio
    /// packet; building the list with LINQ under the lock for every packet
    /// allocated on the hottest path of the server.
    /// </summary>
    private readonly Dictionary<Guid, VoiceSession[]> _rosters = [];

    public VoiceSession Create(
        Guid userId,
        Guid channelId,
        string connectionId,
        int maxPerChannel) =>
        CreateReplacing(userId, channelId, connectionId, maxPerChannel).Session;

    /// <summary>
    /// <see cref="Create"/>, also returning the user's previous session that
    /// the new one replaced (for example on the user's other device).
    /// </summary>
    public (VoiceSession Session, VoiceSession? Replaced) CreateReplacing(
        Guid userId,
        Guid channelId,
        string connectionId,
        int maxPerChannel)
    {
        lock (_gate)
        {
            // The caller's own previous session is replaced below, so it must
            // not count against the limit: otherwise a reconnect into a full
            // channel fails until the old connection times out.
            var channelCount = 0;
            foreach (var member in _rosters.GetValueOrDefault(channelId, []))
            {
                if (member.UserId != userId)
                {
                    channelCount++;
                }
            }

            if (channelCount >= maxPerChannel)
            {
                throw new VoiceException("voice_channel_full");
            }

            VoiceSession? replaced = null;
            if (_byUser.TryGetValue(userId, out var previous))
            {
                replaced = RemoveLocked(previous);
            }

            var session = new VoiceSession
            {
                SessionId = Guid.NewGuid(),
                Number = FreeNumberLocked(),
                Index = FreeIndexLocked(channelId),
                UserId = userId,
                ChannelId = channelId,
                ConnectionId = connectionId,
                Key = RandomNumberGenerator.GetBytes(VoiceProtocol.KeySize),
                CreatedAt = _clock.GetUtcNow(),
                LastSeenTimestamp = _clock.GetTimestamp()
            };

            _byNumber[session.Number] = session;
            _byUser[userId] = session;
            _rosters[channelId] = [.. _rosters.GetValueOrDefault(channelId, []), session];
            logger.LogInformation("Voice session opened for user {UserId} in channel {ChannelId}.", userId, channelId);
            return (session, replaced);
        }
    }

    public VoiceSession? GetByNumber(uint number)
    {
        lock (_gate)
        {
            return _byNumber.GetValueOrDefault(number);
        }
    }

    /// <summary>A random session number no open session has (0 is never used).</summary>
    private uint FreeNumberLocked()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var number = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (number != 0 && !_byNumber.ContainsKey(number))
            {
                return number;
            }
        }
    }

    /// <summary>The smallest member number from 1 that nobody in the room has.</summary>
    private ushort FreeIndexLocked(Guid channelId)
    {
        var taken = _rosters.GetValueOrDefault(channelId, []).Select(member => member.Index).ToHashSet();
        ushort index = 1;
        while (taken.Contains(index))
        {
            index++;
        }

        return index;
    }

    public VoiceSession? GetByUser(Guid userId)
    {
        lock (_gate)
        {
            return _byUser.GetValueOrDefault(userId);
        }
    }

    /// <summary>
    /// Everyone in the channel's voice, as a snapshot that never changes
    /// afterwards (no allocation; see <see cref="_rosters"/>).
    /// </summary>
    public VoiceSession[] GetRoster(Guid channelId)
    {
        lock (_gate)
        {
            return _rosters.GetValueOrDefault(channelId, []);
        }
    }

    public IReadOnlyList<VoiceSession> GetChannelSessions(Guid channelId) => GetRoster(channelId);

    /// <summary>
    /// Removes exactly this session if it is still open, e.g. to undo a join
    /// that failed half-way. A newer session of the same user stays.
    /// </summary>
    public bool Remove(VoiceSession session)
    {
        lock (_gate)
        {
            if (!_byNumber.TryGetValue(session.Number, out var current) || !ReferenceEquals(current, session))
            {
                return false;
            }

            RemoveLocked(session);
            return true;
        }
    }

    public VoiceSession? RemoveByUser(Guid userId)
    {
        lock (_gate)
        {
            return _byUser.TryGetValue(userId, out var session) ? RemoveLocked(session) : null;
        }
    }

    public VoiceSession? RemoveByConnection(string connectionId)
    {
        lock (_gate)
        {
            var session = _byUser.Values.FirstOrDefault(x =>
                string.Equals(x.ConnectionId, connectionId, StringComparison.Ordinal));
            return session is null ? null : RemoveLocked(session);
        }
    }

    public IReadOnlyList<VoiceSession> RemoveByChannel(Guid channelId)
    {
        lock (_gate)
        {
            var removed = _rosters.GetValueOrDefault(channelId, []);
            foreach (var session in removed)
            {
                RemoveLocked(session);
            }

            return removed;
        }
    }

    /// <summary>Removes sessions without a packet for longer than <paramref name="maxSilence"/>.</summary>
    public IReadOnlyList<VoiceSession> RemoveStale(TimeSpan maxSilence)
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            var stale = _byUser.Values
                .Where(x => _clock.GetElapsedTime(x.LastSeenTimestamp, now) > maxSilence)
                .ToArray();

            foreach (var session in stale)
            {
                RemoveLocked(session);
            }

            return stale;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byUser.Count;
            }
        }
    }

    public int CountInChannel(Guid channelId) => GetRoster(channelId).Length;

    private VoiceSession RemoveLocked(VoiceSession session)
    {
        _byNumber.Remove(session.Number);
        _byUser.Remove(session.UserId);
        if (_rosters.TryGetValue(session.ChannelId, out var roster))
        {
            var remaining = Array.FindAll(roster, member => !ReferenceEquals(member, session));
            if (remaining.Length == 0)
            {
                _rosters.Remove(session.ChannelId);
            }
            else
            {
                _rosters[session.ChannelId] = remaining;
            }
        }

        logger.LogInformation("Voice session closed for user {UserId}.", session.UserId);
        return session;
    }
}
