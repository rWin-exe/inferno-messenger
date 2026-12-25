using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Inferno.Shared.Validation;
using Inferno.Shared.Voice;

namespace Inferno.Server.Hubs;

[Authorize]
public sealed class ChatHub(
    PresenceService presence,
    VoiceSessionManager voiceSessions,
    RealtimeRateLimiter rateLimiter,
    ChatService chats,
    DeviceKeyService deviceKeys,
    ChannelService channels,
    WhisperService whispers,
    ReadStateService readStates,
    IDbContextFactory<InfernoDbContext> dbFactory,
    IHubContext<ChatHub> hubContext,
    InfernoOptions options,
    JwtTokenService tokens,
    VoiceEndpoint voiceEndpoint,
    HubConnectionRegistry connections,
    PresenceNotifier presenceNotifier,
    TimeProvider timeProvider,
    ILogger<ChatHub> logger) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var userId = GetUserIdOrThrow();
        var sessionId = Context.User?.SessionId ?? throw new HubException("unauthorized");
        if (!rateLimiter.AllowConnect(userId))
        {
            logger.LogWarning("Rejected connection for {UserId}: reconnecting too often.", userId);
            Context.Abort();
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId);
        if (user is null || user.BannedAt is not null)
        {
            Context.Abort();
            return;
        }

        var connection = presence.Connect(user, Context.ConnectionId);
        if (connection.TooManyConnections)
        {
            logger.LogWarning("Rejected connection for {UserId}: too many sessions.", userId);
            Context.Abort();
            return;
        }

        connections.Register(userId, sessionId, Context, Context.User?.TokenExpiresAt);
        try
        {
            // A ban or the end of this session (signed out, removed from the
            // device list, password change, reset, detected token theft)
            // that landed before Register missed this connection when it
            // aborted the session's connections. That includes a connection
            // whose token was accepted before and whose SignalR handshake
            // was held back until after it: left alone it stayed connected
            // for good, with full access.
            if (Context.User?.TokenNotBefore is not { } notBefore ||
                !await IsSessionActiveAsync(db, userId, sessionId, notBefore))
            {
                Context.Abort();
                return;
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeNames.UserGroup(userId));
            await Clients.Caller.SendAsync(
                RealtimeNames.ClientEvents.PresenceSnapshot,
                new PresenceSnapshotDto(await presenceNotifier.SnapshotForAsync(userId)));

            if (connection.BecameOnline && connection.User is not null)
            {
                await presenceNotifier.PublishAsync(connection.User);
            }

            await base.OnConnectedAsync();
        }
        catch
        {
            // SignalR does not call OnDisconnectedAsync when OnConnectedAsync
            // throws. Undo the registration, or the user would stay "online"
            // and hold one of their connection slots until the next restart.
            connections.Unregister(Context.ConnectionId);
            presence.Disconnect(Context.ConnectionId);
            rateLimiter.RemoveConnection(Context.ConnectionId);
            throw;
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Unregister(Context.ConnectionId);
        var removedVoice = voiceSessions.RemoveByConnection(Context.ConnectionId);

        // An exception means the connection broke (a network change, a
        // timeout): the client is probably reconnecting already, and the
        // member stays listed for a moment instead of going offline and
        // online again for everybody. Without one, it was closed on purpose.
        var disconnect = presence.Disconnect(Context.ConnectionId, closed: exception is null);
        rateLimiter.RemoveConnection(Context.ConnectionId);

        if ((removedVoice is not null || disconnect.LostVoice) &&
            disconnect.User is not null &&
            !disconnect.WentOffline)
        {
            await presenceNotifier.PublishAsync(disconnect.User);
        }

        if (disconnect.WentOffline && disconnect.UserId is { } offlineUserId)
        {
            await hubContext.Clients.All.SendAsync(
                RealtimeNames.ClientEvents.PresenceRemoved,
                offlineUserId);
        }

        if (disconnect.UserId is { } userId)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                await db.Users
                    .Where(x => x.Id == userId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LastSeenAt, timeProvider.GetUtcNow()));
            }
            catch (Exception dbException)
            {
                logger.LogDebug(dbException, "Could not update last seen for {UserId}.", userId);
            }
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task SendMessage(
        Guid channelId,
        string content,
        string? clientNonce,
        Guid[]? attachmentIds,
        string? encryptedContent,
        Guid? replyToMessageId)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        ChannelMessageDelivery delivery;
        try
        {
            delivery = await chats.SendWithAttachmentsAsync(
                userId,
                channelId,
                content,
                clientNonce,
                attachmentIds,
                encryptedContent,
                replyToMessageId,
                Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToAudienceAsync(
            delivery.Audience,
            RealtimeNames.ClientEvents.ReceiveMessage,
            delivery.Message);
    }

    public async Task EditMessage(Guid messageId, string content)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        ChannelMessageDelivery delivery;
        try
        {
            delivery = await chats.EditAsync(userId, messageId, content, Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToAudienceAsync(
            delivery.Audience,
            RealtimeNames.ClientEvents.MessageEdited,
            delivery.Message);
    }

    /// <summary>An encrypted message in a private room gets a new envelope from its author.</summary>
    public async Task EditEncryptedMessage(Guid messageId, string encryptedContent)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        ChannelMessageDelivery delivery;
        try
        {
            delivery = await chats.EditEncryptedAsync(userId, messageId, encryptedContent, Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToAudienceAsync(
            delivery.Audience,
            RealtimeNames.ClientEvents.MessageEdited,
            delivery.Message);
    }

    public async Task DeleteMessage(Guid messageId)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        ChannelMessageDeletion deleted;
        try
        {
            deleted = await chats.DeleteAsync(userId, messageId, Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToAudienceAsync(
            deleted.Audience,
            RealtimeNames.ClientEvents.MessageDeleted,
            deleted.ChannelId,
            deleted.MessageId);
    }

    /// <summary>A reaction in a public room, where the server counts them.</summary>
    public async Task ToggleReaction(Guid messageId, bool isWhisper, string emoji)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");
        try
        {
            // Whispers are encrypted without exception, their reactions too.
            if (isWhisper)
            {
                throw new ChatException("encryption_required", "Reactions in whispers are encrypted.");
            }

            var channelUpdate = await chats.ToggleReactionAsync(
                userId,
                messageId,
                emoji,
                Context.ConnectionAborted);
            await SendToAudienceAsync(
                channelUpdate.Audience,
                RealtimeNames.ClientEvents.ReactionUpdated,
                new ReactionUpdateDto(channelUpdate.MessageId, false, channelUpdate.Reactions, userId, ActorEmoji(channelUpdate.Reactions)));
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }
    }

    /// <summary>
    /// A reaction to an encrypted message (a whisper, a private room) as an
    /// envelope, or null to take it back. Every member gets the envelope;
    /// the server stores it without knowing the emoji.
    /// </summary>
    public async Task SetEncryptedReaction(Guid messageId, bool isWhisper, string? encryptedContent)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");
        try
        {
            if (isWhisper)
            {
                var update = await whispers.SetEncryptedReactionAsync(userId, messageId, encryptedContent, Context.ConnectionAborted);
                await SendToWhisperParticipants(
                    userId,
                    update.OtherUserId,
                    RealtimeNames.ClientEvents.EncryptedReactionUpdated,
                    update.Update);
                return;
            }

            var channelUpdate = await chats.SetEncryptedReactionAsync(userId, messageId, encryptedContent, Context.ConnectionAborted);
            await SendToAudienceAsync(
                channelUpdate.Audience,
                RealtimeNames.ClientEvents.EncryptedReactionUpdated,
                channelUpdate.Update);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }
    }

    /// <summary>
    /// Marks a room or whisper as read up to the newest message the client
    /// has shown (its send time as the server reported it).
    /// </summary>
    public Task MarkReadUpTo(Guid targetId, bool isWhisper, DateTimeOffset readUpTo) =>
        MarkReadCoreAsync(targetId, isWhisper, readUpTo);

    /// <summary>
    /// Marks many rooms and whispers as read in one call ("mark all as
    /// read"). Thirty single pushes used up the read budget, and every push
    /// after it was dropped.
    /// </summary>
    public async Task MarkReadMany(ReadMarkDto[]? marks)
    {
        if (marks is null || marks.Length == 0)
        {
            return;
        }

        if (marks.Length > RealtimeLimits.MaxReadMarksPerCall)
        {
            throw new HubException("read_batch_invalid");
        }

        // Ten entries cost as much as one single push.
        EnsureRate(rateLimiter.AllowRead(Context.ConnectionId, cost: (marks.Length + 9) / 10), "rate_limited");
        var userId = GetUserIdOrThrow();
        var updates = await readStates.MarkManyAsync(userId, marks, Context.ConnectionAborted);
        foreach (var update in updates)
        {
            if (update.Advanced)
            {
                await Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                    RealtimeNames.ClientEvents.ReadStateChanged,
                    update.State,
                    Context.ConnectionAborted);
            }
            else
            {
                await Clients.Caller.SendAsync(
                    RealtimeNames.ClientEvents.ReadStateChanged,
                    update.State,
                    Context.ConnectionAborted);
            }
        }
    }

    private async Task MarkReadCoreAsync(Guid targetId, bool isWhisper, DateTimeOffset readUpTo)
    {
        if (!rateLimiter.AllowRead(Context.ConnectionId))
        {
            // The client retries after a moment instead of losing the read state.
            throw new HubException("rate_limited");
        }

        var userId = GetUserIdOrThrow();
        try
        {
            var update = await readStates.MarkReadAsync(
                userId,
                targetId,
                isWhisper,
                readUpTo,
                Context.ConnectionAborted);

            // The caller's other devices only need to hear about a change; the
            // caller itself always gets the stored state, which may be newer
            // than what it pushed.
            if (update.Advanced)
            {
                await Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                    RealtimeNames.ClientEvents.ReadStateChanged,
                    update.State,
                    Context.ConnectionAborted);
            }
            else
            {
                await Clients.Caller.SendAsync(
                    RealtimeNames.ClientEvents.ReadStateChanged,
                    update.State,
                    Context.ConnectionAborted);
            }
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }
    }

    public async Task StartTyping(Guid channelId)
    {
        if (!rateLimiter.AllowTyping(Context.ConnectionId) || channelId == Guid.Empty)
        {
            return;
        }

        var userId = GetUserIdOrThrow();
        if (presence.IsMuted(userId, timeProvider.GetUtcNow()))
        {
            // A mute silences everything the others get to see.
            return;
        }

        var displayName = Context.User?.FindFirst("display_name")?.Value ?? "Someone";
        var audience = await channels.GetAudienceAsync(channelId, Context.ConnectionAborted);
        if (audience is null)
        {
            return;
        }

        if (!audience.IsPrivate)
        {
            await Clients.Others.SendAsync(
                RealtimeNames.ClientEvents.Typing,
                new TypingDto(channelId, userId, displayName));
            return;
        }

        if (!await channels.CanAccessAsync(userId, channelId, Context.ConnectionAborted))
        {
            return;
        }

        var groups = audience.MemberIds
            .Where(memberId => memberId != userId)
            .Select(RealtimeNames.UserGroup)
            .ToArray();
        if (groups.Length > 0)
        {
            await Clients.Groups(groups).SendAsync(
                RealtimeNames.ClientEvents.Typing,
                new TypingDto(channelId, userId, displayName));
        }
    }

    public async Task SendWhisper(
        Guid conversationId,
        string content,
        string? clientNonce,
        Guid[]? attachmentIds,
        string? encryptedContent,
        Guid? replyToMessageId)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        WhisperDelivery delivery;
        try
        {
            delivery = await whispers.SendWithAttachmentsAsync(
                userId,
                conversationId,
                content,
                clientNonce,
                attachmentIds,
                encryptedContent,
                replyToMessageId,
                Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToWhisperParticipants(
            userId,
            delivery.OtherUserId,
            RealtimeNames.ClientEvents.ReceiveWhisper,
            delivery.Message);
    }

    /// <summary>A whisper gets a new envelope from its author.</summary>
    public async Task EditWhisper(Guid messageId, string encryptedContent)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        WhisperDelivery delivery;
        try
        {
            delivery = await whispers.EditAsync(userId, messageId, encryptedContent, Context.ConnectionAborted);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }

        await SendToWhisperParticipants(
            userId,
            delivery.OtherUserId,
            RealtimeNames.ClientEvents.WhisperEdited,
            delivery.Message);
    }

    public async Task DeleteWhisper(Guid messageId)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowMessage(userId), "rate_limited");

        try
        {
            var deleted = await whispers.DeleteAsync(userId, messageId, Context.ConnectionAborted);
            await SendToWhisperParticipants(
                userId,
                deleted.OtherUserId,
                RealtimeNames.ClientEvents.WhisperDeleted,
                deleted.ConversationId,
                deleted.MessageId);
        }
        catch (ChatException ex)
        {
            throw new HubException(ex.Code);
        }
    }

    public async Task StartWhisperTyping(Guid conversationId)
    {
        if (!rateLimiter.AllowTyping(Context.ConnectionId))
        {
            return;
        }

        var userId = GetUserIdOrThrow();
        if (presence.IsMuted(userId, timeProvider.GetUtcNow()))
        {
            return;
        }

        var otherUserId = await whispers.GetOtherUserIdAsync(userId, conversationId, Context.ConnectionAborted);
        if (otherUserId is null)
        {
            return;
        }

        var displayName = Context.User?.FindFirst("display_name")?.Value ?? "Someone";
        await Clients.Group(RealtimeNames.UserGroup(otherUserId.Value)).SendAsync(
            RealtimeNames.ClientEvents.WhisperTyping,
            new WhisperTypingDto(conversationId, userId, displayName));
    }

    public Task<long> Ping() => Task.FromResult(timeProvider.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>
    /// Keeps this connection authenticated past the expiry of the token it
    /// was opened with: the client hands over each new access token. Without
    /// it the connection is closed once its token has expired (see
    /// <see cref="HubAuthenticationSweeper"/>), so a connection opened with
    /// an intercepted token ends with that token.
    /// </summary>
    public async Task RenewAuthentication(string? accessToken)
    {
        var userId = GetUserIdOrThrow();
        EnsureRate(rateLimiter.AllowRenewal(Context.ConnectionId), "rate_limited");
        var token = string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096
            ? null
            : tokens.Read(accessToken);

        // Only a token of the session the connection was opened in: one of
        // another session does not carry a connection over.
        if (token is null || token.UserId != userId || token.SessionId != Context.User?.SessionId)
        {
            throw new HubException("unauthorized");
        }

        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await IsSessionActiveAsync(db, userId, token.SessionId, token.NotBefore))
        {
            throw new HubException("unauthorized");
        }

        connections.Renew(Context.ConnectionId, userId, token.SessionId, token.ExpiresAt);
    }

    /// <summary>
    /// The session has not ended, its account is not banned, and the token
    /// (valid from <paramref name="notBefore"/>) is not older than the
    /// session's cut-off.
    /// </summary>
    private static async Task<bool> IsSessionActiveAsync(InfernoDbContext db, Guid userId, Guid sessionId, DateTime notBefore)
    {
        var session = await db.UserSessions.AsNoTracking()
            .Where(item =>
                item.Id == sessionId &&
                item.UserId == userId &&
                item.RevokedAt == null &&
                item.User.BannedAt == null)
            .Select(item => new { item.TokensNotBefore })
            .FirstOrDefaultAsync();
        return session is not null && !AuthService.IsBeforeCutOff(session.TokensNotBefore, notBefore);
    }

    public async Task SetStatus(string status)
    {
        EnsureRate(rateLimiter.AllowStatus(Context.ConnectionId), "rate_limited");
        var userId = GetUserIdOrThrow();
        var normalized = ChatText.NormalizeSingleLine(status);
        if (normalized.Length > options.Limits.StatusMaxLength)
        {
            throw new HubException("status_invalid");
        }

        await using var db = await dbFactory.CreateDbContextAsync(Context.ConnectionAborted);
        var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, Context.ConnectionAborted)
                   ?? throw new HubException("unauthorized");
        if (user.BannedAt is not null)
        {
            throw new HubException("banned");
        }

        if (string.Equals(user.Status, normalized, StringComparison.Ordinal))
        {
            return;
        }

        if (user.MutedUntil > timeProvider.GetUtcNow())
        {
            throw new HubException("muted");
        }

        user.Status = normalized;
        await db.SaveChangesAsync(Context.ConnectionAborted);

        var state = presence.UpdateStatus(userId, normalized);
        if (state is not null)
        {
            await presenceNotifier.PublishAsync(state);
        }
    }

    public async Task<VoiceTicketDto> JoinVoice(Guid channelId)
    {
        EnsureRate(rateLimiter.AllowVoiceControl(Context.ConnectionId), "rate_limited");
        var userId = GetUserIdOrThrow();

        await using (var db = await dbFactory.CreateDbContextAsync(Context.ConnectionAborted))
        {
            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == userId, Context.ConnectionAborted)
                ?? throw new HubException("unauthorized");
            if (user.BannedAt is not null)
            {
                throw new HubException("banned");
            }

            if (user.MutedUntil > timeProvider.GetUtcNow())
            {
                throw new HubException("muted");
            }

            if (!await db.Channels.AnyAsync(x => x.Id == channelId, Context.ConnectionAborted))
            {
                throw new HubException("channel_not_found");
            }

            if (!await channels.CanAccessAsync(userId, channelId, Context.ConnectionAborted))
            {
                throw new HubException("forbidden");
            }
        }

        VoiceSession session;
        VoiceSession? replaced;
        try
        {
            (session, replaced) = voiceSessions.CreateReplacing(
                userId,
                channelId,
                Context.ConnectionId,
                options.Voice.MaxUsersPerChannel);
        }
        catch (VoiceException ex)
        {
            throw new HubException(ex.Code);
        }

        // A mute, ban or removal from the room that landed between the checks
        // above and creating the session only cleaned up sessions that
        // already existed; this one would have survived it.
        if (await IsVoiceRevokedAsync(userId, channelId))
        {
            voiceSessions.Remove(session);
            throw new HubException("forbidden");
        }

        if (!presence.SetVoice(userId, Context.ConnectionId, channelId, false, false))
        {
            // Without presence the session would linger, keep a slot in the
            // channel and accept UDP packets until the connection closes.
            voiceSessions.Remove(session);
            throw new HubException("unauthorized");
        }

        // The user went on in voice on another device. Told before the
        // presence update (messages to one connection keep their order), the
        // other device stops instead of taking the session back: both used
        // to rejoin in turn, forever.
        if (replaced is not null &&
            !string.Equals(replaced.ConnectionId, Context.ConnectionId, StringComparison.Ordinal))
        {
            await Clients.Client(replaced.ConnectionId).SendAsync(
                RealtimeNames.ClientEvents.VoiceSessionReplaced,
                new VoiceSessionReplacedDto(replaced.ChannelId),
                Context.ConnectionAborted);
        }

        var state = presence.Get(userId);
        if (state is not null)
        {
            await presenceNotifier.PublishAsync(state);
        }

        var host = options.Voice.AdvertisedHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            host = Context.GetHttpContext()?.Request.Host.Host ?? string.Empty;
            host = host.Trim('[', ']');
        }

        return new VoiceTicketDto(
            channelId,
            host,
            voiceEndpoint.IsBound ? voiceEndpoint.Port : options.Voice.Port,
            session.Number,
            VoiceProtocol.EncodeKey(session.Key),
            session.SessionId,
            VoiceProtocol.SampleRate,
            VoiceProtocol.FrameSizeMs,
            options.Voice.Bitrate);
    }

    public async Task<VoicePeerDto[]> GetVoicePeers(Guid channelId)
    {
        EnsureRate(rateLimiter.AllowVoiceControl(Context.ConnectionId), "rate_limited");
        var userId = GetUserIdOrThrow();
        var ownSession = voiceSessions.GetByUser(userId);
        if (ownSession is null || ownSession.ChannelId != channelId)
        {
            throw new HubException("not_in_voice");
        }

        var members = voiceSessions.GetChannelSessions(channelId);
        if (members.Count == 0)
        {
            return [];
        }

        var memberIds = members.Select(member => member.UserId).ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(Context.ConnectionAborted);
        var names = await db.Users.AsNoTracking()
            .Where(user => memberIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.DisplayName, Context.ConnectionAborted);
        var devices = await deviceKeys.GetForUsersAsync(memberIds, Context.ConnectionAborted);
        return members
            .Select(member => new VoicePeerDto(
                member.UserId,
                names.GetValueOrDefault(member.UserId, "Unbekannt"),
                devices.Where(device => device.UserId == member.UserId).ToArray(),
                member.SessionId,
                member.Index))
            .ToArray();
    }

    public async Task SendVoiceKeys(Guid channelId, VoiceKeyDeliveryDto[]? deliveries)
    {
        EnsureRate(rateLimiter.AllowVoiceKeys(Context.ConnectionId), "rate_limited");
        if (deliveries is null || deliveries.Length == 0 || deliveries.Length > 64)
        {
            throw new HubException("voice_key_invalid");
        }

        var senderId = GetUserIdOrThrow();
        var sender = voiceSessions.GetByUser(senderId);
        if (sender is null || sender.ChannelId != channelId)
        {
            throw new HubException("not_in_voice");
        }

        foreach (var delivery in deliveries)
        {
            if (delivery is null ||
                delivery.TargetUserId == senderId ||
                string.IsNullOrWhiteSpace(delivery.Envelope) ||
                delivery.Envelope.Length > VoiceE2eeCrypto.MaxEnvelopeLength)
            {
                continue;
            }

            var target = voiceSessions.GetByUser(delivery.TargetUserId);
            if (target is null || target.ChannelId != channelId)
            {
                continue;
            }

            await hubContext.Clients.Group(RealtimeNames.UserGroup(delivery.TargetUserId)).SendAsync(
                RealtimeNames.ClientEvents.VoiceKeyReceived,
                new VoiceKeyReceivedDto(channelId, senderId, delivery.Envelope),
                Context.ConnectionAborted);
        }
    }

    /// <summary>
    /// Asks the voice room for the current key; the key leader signs
    /// <paramref name="nonce"/> into its answer, which proves to the
    /// requester that the key is not an old one handed out again.
    /// </summary>
    public Task RequestVoiceKey(Guid channelId, string? nonce)
    {
        if (!VoiceE2eeCrypto.IsValidRequestNonce(nonce))
        {
            throw new HubException("voice_key_invalid");
        }

        return RequestVoiceKeyCoreAsync(channelId, nonce!);
    }

    private async Task RequestVoiceKeyCoreAsync(Guid channelId, string nonce)
    {
        EnsureRate(rateLimiter.AllowVoiceKeys(Context.ConnectionId), "rate_limited");
        var userId = GetUserIdOrThrow();
        var session = voiceSessions.GetByUser(userId);
        if (session is null || session.ChannelId != channelId)
        {
            throw new HubException("not_in_voice");
        }

        foreach (var target in voiceSessions.GetChannelSessions(channelId).Where(target => target.UserId != userId))
        {
            await Clients.Group(RealtimeNames.UserGroup(target.UserId)).SendAsync(
                RealtimeNames.ClientEvents.VoiceKeyRequested,
                new VoiceKeyRequestedDto(channelId, userId, nonce),
                Context.ConnectionAborted);
        }
    }

    public async Task UpdateVoiceState(bool selfMuted, bool selfDeafened, bool keyMissing)
    {
        EnsureRate(rateLimiter.AllowVoiceControl(Context.ConnectionId), "rate_limited");
        var userId = GetUserIdOrThrow();
        var session = voiceSessions.GetByUser(userId);
        if (session is null ||
            !string.Equals(session.ConnectionId, Context.ConnectionId, StringComparison.Ordinal))
        {
            throw new HubException("not_in_voice");
        }

        var state = presence.UpdateVoiceState(userId, Context.ConnectionId, selfMuted, selfDeafened, keyMissing);
        if (state is not null)
        {
            await presenceNotifier.PublishAsync(state);
        }
    }

    public async Task LeaveVoice()
    {
        var userId = GetUserIdOrThrow();
        var session = voiceSessions.GetByUser(userId);
        if (session is not null &&
            string.Equals(session.ConnectionId, Context.ConnectionId, StringComparison.Ordinal))
        {
            // Exactly this session: a join from the user's other device that
            // landed in between must stay.
            voiceSessions.Remove(session);
        }

        var state = presence.ClearVoice(userId, Context.ConnectionId);
        if (state is not null)
        {
            await presenceNotifier.PublishAsync(state);
        }
    }

    private async Task<bool> IsVoiceRevokedAsync(Guid userId, Guid channelId)
    {
        await using var db = await dbFactory.CreateDbContextAsync(Context.ConnectionAborted);
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.BannedAt, x.MutedUntil })
            .FirstOrDefaultAsync(Context.ConnectionAborted);
        return user is null ||
               user.BannedAt is not null ||
               user.MutedUntil > timeProvider.GetUtcNow() ||
               !await channels.CanAccessAsync(userId, channelId, Context.ConnectionAborted);
    }

    /// <summary>The toggling member's reaction (the list is computed from their point of view).</summary>
    private static string? ActorEmoji(IReadOnlyList<ReactionDto> reactions) =>
        reactions.FirstOrDefault(reaction => reaction.ReactedByMe)?.Emoji;

    private Guid GetUserIdOrThrow() =>
        Context.User?.UserId ?? throw new HubException("unauthorized");

    private static void EnsureRate(bool allowed, string code)
    {
        if (!allowed)
        {
            throw new HubException(code);
        }
    }

    private async Task SendToAudienceAsync(
        ChannelAudience audience,
        string eventName,
        params object?[] arguments)
    {
        if (!audience.IsPrivate)
        {
            await Clients.All.SendCoreAsync(eventName, arguments);
            return;
        }

        var groups = audience.MemberIds.Select(RealtimeNames.UserGroup).ToArray();
        if (groups.Length > 0)
        {
            await Clients.Groups(groups).SendCoreAsync(eventName, arguments);
        }
    }

    private async Task SendToWhisperParticipants(
        Guid userId,
        Guid otherUserId,
        string eventName,
        params object?[] arguments)
    {
        await Clients.Group(RealtimeNames.UserGroup(userId)).SendCoreAsync(eventName, arguments);
        if (otherUserId != userId)
        {
            await Clients.Group(RealtimeNames.UserGroup(otherUserId)).SendCoreAsync(eventName, arguments);
        }
    }
}
