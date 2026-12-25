using System.Collections.Concurrent;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Services;

public sealed record ScreenShareFrame(byte[] Bytes, ScreenShareInfoDto Info);

/// <summary>
/// The screen shares of the voice rooms. A share belongs to the call: only
/// a member in the voice of the room shares or watches, and the images are
/// sealed with a key of the call (<see cref="ScreenFrameCrypto"/>). The
/// server keeps the newest one in memory and hands it out as it is; it can
/// check its shape, not its content.
/// </summary>
public sealed class ScreenShareService(
    ChannelService channels,
    VoiceSessionManager voiceSessions,
    TimeProvider timeProvider,
    ILogger<ScreenShareService> logger)
{
    public const string NeedsVoiceCode = "screen_share_needs_voice";

    public const int MaxFrameBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Shares one member may run at once. Each keeps up to
    /// <see cref="MaxFrameBytes"/> in memory, and private rooms are cheap to
    /// create, so without a bound one member could pin a lot of memory.
    /// </summary>
    internal const int MaxSharesPerUser = 2;

    /// <summary>Shares on the whole server (at most 128 MiB of frames).</summary>
    internal const int MaxShares = 64;

    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(12);
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Guid, ShareState> _shares = new();

    /// <summary>Shares ended for lack of frames that the rooms were not told about yet.</summary>
    private readonly List<ScreenShareInfoDto> _expired = [];
    private const int MaxUnannouncedExpired = 256;

    public async Task<ScreenShareInfoDto> StartAsync(
        Guid userId,
        string ownerName,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        if (!await channels.CanAccessAsync(userId, channelId, cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        EnsureInVoice(userId, channelId);
        lock (_gate)
        {
            PruneStale();
            if (_shares.TryGetValue(channelId, out var existing))
            {
                if (existing.OwnerId != userId)
                {
                    throw new ChatException("screen_share_active", "Another member is already sharing this room.");
                }

                return existing.ToInfo(channelId);
            }

            if (_shares.Values.Count(share => share.OwnerId == userId) >= MaxSharesPerUser)
            {
                throw new ChatException("screen_share_limit", "Stop one of your screen shares first.");
            }

            if (_shares.Count >= MaxShares)
            {
                throw new ChatException(
                    "server_busy",
                    "Too many screen shares are running on this server.",
                    StatusCodes.Status503ServiceUnavailable);
            }

            var state = new ShareState(userId, ownerName, timeProvider.GetUtcNow());
            _shares[channelId] = state;
            logger.LogInformation("Screen share started in channel {ChannelId} by {UserId}.", channelId, userId);
            return state.ToInfo(channelId);
        }
    }

    /// <summary>
    /// Frame responses one account may have in flight (a viewer polls one
    /// at a time; this leaves room for a second window and a retry).
    /// </summary>
    internal const int MaxFrameReadsPerUser = 4;

    /// <summary>
    /// How long delivering one frame may take. A viewer that does not read
    /// is cut off instead of holding the response open.
    /// </summary>
    internal static readonly TimeSpan FrameWriteTimeout = TimeSpan.FromSeconds(10);

    private const int FrameChunkBytes = 64 * 1024;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _frameReads = new();

    /// <summary>True when the caller is the member sharing in this room right now.</summary>
    public bool IsSharing(Guid userId, Guid channelId)
    {
        lock (_gate)
        {
            return _shares.TryGetValue(channelId, out var state) && state.OwnerId == userId;
        }
    }

    /// <summary>
    /// Reserves one of the account's frame responses; false when it has too
    /// many in flight. Pair with <see cref="EndFrameRead"/>.
    /// </summary>
    public bool TryBeginFrameRead(Guid userId)
    {
        var count = _frameReads.AddOrUpdate(userId, 1, static (_, current) => current + 1);
        if (count <= MaxFrameReadsPerUser)
        {
            return true;
        }

        EndFrameRead(userId);
        return false;
    }

    public void EndFrameRead(Guid userId)
    {
        if (_frameReads.AddOrUpdate(userId, 0, static (_, current) => Math.Max(0, current - 1)) == 0)
        {
            // Racing a new read at worst drops a fresh "1": one response
            // more than the limit, once.
            _frameReads.TryRemove(new KeyValuePair<Guid, int>(userId, 0));
        }
    }

    /// <summary>
    /// Sends a frame in pieces and gives up on a viewer that does not read.
    /// Written in one piece, the server buffered the whole frame (up to
    /// 2 MiB) for every response until its client fetched it; a member
    /// polling frames and reading at a trickle held gigabytes that way.
    /// </summary>
    public static async Task WriteFrameAsync(HttpContext context, byte[] frame)
    {
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = frame.Length;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(FrameWriteTimeout);
        try
        {
            for (var offset = 0; offset < frame.Length; offset += FrameChunkBytes)
            {
                var length = Math.Min(FrameChunkBytes, frame.Length - offset);
                await context.Response.Body.WriteAsync(frame.AsMemory(offset, length), deadline.Token);
                await context.Response.Body.FlushAsync(deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
    }

    public async Task<ScreenShareInfoDto> UploadFrameAsync(
        Guid userId,
        Guid channelId,
        byte[] frame,
        CancellationToken cancellationToken)
    {
        if (!await channels.CanAccessAsync(userId, channelId, cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        if (frame.Length > MaxFrameBytes || !ScreenFrameCrypto.IsWellFormed(frame))
        {
            throw new ChatException("screen_frame_invalid", "The screen frame is not a sealed frame or too large.");
        }

        EnsureInVoice(userId, channelId);

        lock (_gate)
        {
            // Release frames of shares nobody feeds any more, also when no one
            // happens to be watching.
            PruneStale();
            if (!_shares.TryGetValue(channelId, out var state))
            {
                throw new ChatException("screen_share_not_found", "No screen share is active.");
            }

            if (state.OwnerId != userId)
            {
                throw new ChatException("forbidden", "Only the owner can upload screen frames.");
            }

            state.Frame = frame;
            state.Version++;
            state.UpdatedAt = timeProvider.GetUtcNow();
            return state.ToInfo(channelId);
        }
    }

    public async Task<ScreenShareInfoDto?> GetInfoAsync(
        Guid userId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        if (!await channels.CanAccessAsync(userId, channelId, cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        lock (_gate)
        {
            PruneStale();
            return _shares.TryGetValue(channelId, out var state)
                ? state.ToInfo(channelId)
                : null;
        }
    }

    public async Task<ScreenShareFrame?> GetFrameAsync(
        Guid userId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        if (!await channels.CanAccessAsync(userId, channelId, cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        // Only the members of the call hold the key; nobody else gets even
        // the ciphertext.
        EnsureInVoice(userId, channelId);
        lock (_gate)
        {
            PruneStale();
            if (!_shares.TryGetValue(channelId, out var state) || state.Frame is null)
            {
                return null;
            }

            return new ScreenShareFrame(state.Frame, state.ToInfo(channelId));
        }
    }

    public ScreenShareInfoDto? Stop(Guid userId, Guid channelId)
    {
        lock (_gate)
        {
            if (!_shares.TryGetValue(channelId, out var state))
            {
                return null;
            }

            if (state.OwnerId != userId)
            {
                throw new ChatException("forbidden", "Only the owner can stop this screen share.");
            }

            _shares.TryRemove(channelId, out _);
            logger.LogInformation("Screen share stopped in channel {ChannelId} by {UserId}.", channelId, userId);
            return state.ToInfo(channelId);
        }
    }

    /// <summary>
    /// Ends every screen share <paramref name="userId"/> owns, e.g. when a
    /// moderator mutes, kicks or bans them. Returns the shares that were
    /// running so the caller can tell their rooms.
    /// </summary>
    public IReadOnlyList<ScreenShareInfoDto> StopForUser(Guid userId)
    {
        lock (_gate)
        {
            var stopped = new List<ScreenShareInfoDto>();
            foreach (var pair in _shares.Where(pair => pair.Value.OwnerId == userId).ToArray())
            {
                if (_shares.TryRemove(pair.Key, out var state))
                {
                    stopped.Add(state.ToInfo(pair.Key));
                    logger.LogInformation(
                        "Screen share in channel {ChannelId} by {UserId} was ended by moderation.",
                        pair.Key,
                        userId);
                }
            }

            return stopped;
        }
    }

    /// <summary>
    /// Ends the shares whose owner sent no frame for <see cref="StaleAfter"/>
    /// (a client that crashed or lost its connection) and returns each once,
    /// so the rooms can be told. They used to disappear silently: everyone in
    /// the room kept seeing "… teilt den Bildschirm" until they switched
    /// rooms, the owner too after restarting the app.
    /// </summary>
    public IReadOnlyList<ScreenShareInfoDto> CollectExpired()
    {
        lock (_gate)
        {
            PruneStale();
            if (_expired.Count == 0)
            {
                return [];
            }

            // A share started in the same room since then was announced on
            // its own; announcing the old one as stopped would hide it.
            var expired = _expired.Where(info => !_shares.ContainsKey(info.ChannelId)).ToArray();
            _expired.Clear();
            return expired;
        }
    }

    private void EnsureInVoice(Guid userId, Guid channelId)
    {
        if (voiceSessions.GetByUser(userId)?.ChannelId != channelId)
        {
            throw new ChatException(
                NeedsVoiceCode,
                "A screen share is part of the call: join the voice of this room first.",
                StatusCodes.Status403Forbidden);
        }
    }

    private void PruneStale()
    {
        var cutoff = timeProvider.GetUtcNow() - StaleAfter;
        foreach (var (channelId, share) in _shares)
        {
            if (share.UpdatedAt < cutoff && _shares.TryRemove(channelId, out _))
            {
                logger.LogInformation(
                    "Screen share in channel {ChannelId} by {UserId} ended: no frame for {Seconds} s.",
                    channelId,
                    share.OwnerId,
                    StaleAfter.TotalSeconds);
                if (_expired.Count < MaxUnannouncedExpired)
                {
                    _expired.Add(share.ToInfo(channelId));
                }
            }
        }
    }

    private sealed class ShareState(Guid ownerId, string ownerName, DateTimeOffset startedAt)
    {
        public Guid OwnerId { get; } = ownerId;
        public string OwnerName { get; } = ownerName;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset UpdatedAt { get; set; } = startedAt;
        public long Version { get; set; }
        public byte[]? Frame { get; set; }

        public ScreenShareInfoDto ToInfo(Guid channelId) =>
            new(channelId, OwnerId, OwnerName, StartedAt, UpdatedAt, Version);
    }
}
