using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

public sealed record ChannelAudience(Guid ChannelId, bool IsPrivate, IReadOnlyList<Guid> MemberIds);

public sealed class ChannelService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    PresenceService presence,
    TimeProvider timeProvider,
    ILogger<ChannelService> logger,
    InfernoLimits? limits = null)
{
    /// <summary>Private rooms one member may own.</summary>
    internal const int MaxPrivateRoomsPerOwner = 25;

    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;

    /// <summary>
    /// Serializes creating rooms, changing who belongs to a private one and
    /// replacing its code. Each of these reads a count or a row and then
    /// writes; in parallel, several requests saw the same count (more private
    /// rooms or members than allowed), two rooms could take the same name and
    /// fail with a database error, a join by code could land after the owner
    /// had removed the member, and a proof stored while the code was replaced
    /// would be dropped with nobody naming its member. Inferno is single-node
    /// (ADR-001) and these are rare, short operations, so an in-process gate
    /// is sufficient.
    /// </summary>
    private readonly SemaphoreSlim _roomGate = new(1, 1);

    private async Task<T> SerializedAsync<T>(Func<Task<T>> change, CancellationToken cancellationToken)
    {
        await _roomGate.WaitAsync(cancellationToken);
        try
        {
            return await change();
        }
        finally
        {
            _roomGate.Release();
        }
    }

    private Task SerializedAsync(Func<Task> change, CancellationToken cancellationToken) =>
        SerializedAsync(
            async () =>
            {
                await change();
                return true;
            },
            cancellationToken);

    public async Task<IReadOnlyList<ChannelDto>> GetAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channels = await db.Channels
            .AsNoTracking()
            .Where(channel => !channel.IsPrivate ||
                              channel.OwnerId == userId ||
                              channel.Members.Any(member => member.UserId == userId))
            .OrderBy(x => x.Position)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);
        var states = await db.ReadStates
            .AsNoTracking()
            .Where(state => state.UserId == userId && !state.IsWhisper)
            .ToDictionaryAsync(state => state.TargetId, state => state.LastReadAt, cancellationToken);

        // When this account joined each private room: its history there starts then.
        var joinedAt = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.UserId == userId)
            .ToDictionaryAsync(member => member.ChannelId, member => member.JoinedAt, cancellationToken);

        var now = timeProvider.GetUtcNow();
        var missingStates = channels
            .Where(channel => !states.ContainsKey(channel.Id))
            .ToArray();
        if (missingStates.Length > 0)
        {
            // No read state means this user never opened the room. Start at
            // the moment the user gained access to it, not at "now": a new
            // account does not get the existing history as unread, but
            // messages written since an invite to a private room, or since a
            // room was created, are not marked as read just by loading the
            // list after having been offline.
            var accountCreatedAt = await db.Users.AsNoTracking()
                .Where(user => user.Id == userId)
                .Select(user => user.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            foreach (var channel in missingStates)
            {
                var accessSince = channel.IsPrivate && joinedAt.TryGetValue(channel.Id, out var joined)
                    ? joined
                    : channel.CreatedAt > accountCreatedAt ? channel.CreatedAt : accountCreatedAt;
                var baseline = accessSince < now ? accessSince : now;
                db.ReadStates.Add(new ReadState
                {
                    UserId = userId,
                    IsWhisper = false,
                    TargetId = channel.Id,
                    LastReadAt = baseline
                });
                states[channel.Id] = baseline;
            }
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another device may have created the same baseline concurrently.
                db.ChangeTracker.Clear();
            }
        }

        var channelIds = channels.Select(channel => channel.Id).ToArray();
        // Counted per room and only up to the cap, so a long absence from a
        // busy room does not make every list request walk the whole backlog.
        // The newest unread message is one step back from the end of the
        // (room, send time) index. A message whose time is up counts no
        // more, also before the sweep removes it.
        var unreadCounts = await db.ReadStates.AsNoTracking()
            .Where(state => state.UserId == userId &&
                            !state.IsWhisper &&
                            channelIds.Contains(state.TargetId))
            .Select(state => new
            {
                state.TargetId,
                Count = db.Messages
                    .Where(message => message.ChannelId == state.TargetId &&
                                      message.SentAt > state.LastReadAt &&
                                      message.AuthorId != userId &&
                                      (message.ExpiresAt == null || message.ExpiresAt > now))
                    .Take(UnreadCounts.Cap)
                    .Count(),
                Newest = db.Messages
                    .Where(message => message.ChannelId == state.TargetId &&
                                      message.SentAt > state.LastReadAt &&
                                      message.AuthorId != userId &&
                                      (message.ExpiresAt == null || message.ExpiresAt > now))
                    .OrderByDescending(message => message.SentAt)
                    .Select(message => (DateTimeOffset?)message.SentAt)
                    .FirstOrDefault()
            })
            .ToDictionaryAsync(item => item.TargetId, cancellationToken);

        // The newest message each room shows this account, for the preview
        // and the order of the chat list: in a private room only from the
        // account's join on, as its history, and none whose time is up.
        var newestIds = await db.Channels.AsNoTracking()
            .Where(channel => channelIds.Contains(channel.Id))
            .Select(channel => new
            {
                channel.Id,
                MessageId = db.Messages
                    .Where(message => message.ChannelId == channel.Id &&
                                      (message.ExpiresAt == null || message.ExpiresAt > now) &&
                                      (!channel.IsPrivate || db.ChannelMembers.Any(member =>
                                          member.ChannelId == channel.Id &&
                                          member.UserId == userId &&
                                          member.JoinedAt <= message.SentAt)))
                    .OrderByDescending(message => message.SentAt)
                    .ThenByDescending(message => message.Id)
                    .Select(message => (Guid?)message.Id)
                    .FirstOrDefault()
            })
            .Where(item => item.MessageId != null)
            .ToDictionaryAsync(item => item.Id, item => item.MessageId!.Value, cancellationToken);
        var newestMessageIds = newestIds.Values.ToArray();
        var newestMessages = await db.Messages.AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => newestMessageIds.Contains(message.Id))
            .ToDictionaryAsync(message => message.Id, cancellationToken);

        var result = new List<ChannelDto>(channels.Count);
        foreach (var channel in channels)
        {
            DateTimeOffset? lastRead = states.TryGetValue(channel.Id, out var lastReadValue)
                ? lastReadValue
                : null;
            var unread = unreadCounts.GetValueOrDefault(channel.Id);
            var hasUnread = unread is { Count: > 0 };
            result.Add(new ChannelDto(
                channel.Id,
                channel.Name,
                channel.Topic,
                channel.Position,
                channel.IsDefault,
                channel.CreatedAt,
                channel.IsPrivate,
                channel.OwnerId,
                lastRead,
                hasUnread ? unread!.Count : 0,
                hasUnread ? unread!.Newest : null,
                DtoMapper.ToTimerDto(channel),
                channel.IsPrivate && joinedAt.TryGetValue(channel.Id, out var memberSince) ? memberSince : null,
                newestIds.TryGetValue(channel.Id, out var newestId) && newestMessages.TryGetValue(newestId, out var newest)
                    ? DtoMapper.ToMessageDto(newest)
                    : null));
        }

        return result;
    }

    public Task<ChannelDto> CreateAsync(CreateChannelRequest request, CancellationToken cancellationToken) =>
        SerializedAsync(() => CreateCoreAsync(request, cancellationToken), cancellationToken);

    private async Task<ChannelDto> CreateCoreAsync(CreateChannelRequest request, CancellationToken cancellationToken)
    {
        var (name, topic) = Validate(request.Name, request.Topic, _limits);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.Channels.AnyAsync(x => !x.IsPrivate && x.Name == name, cancellationToken))
        {
            throw new ChatException("channel_name_taken", "A room with this name already exists.");
        }

        var position = await db.Channels.MaxAsync(x => (int?)x.Position, cancellationToken) ?? -1;
        var channel = new Channel
        {
            Id = Guid.NewGuid(),
            Name = name,
            Topic = topic,
            Position = position + 1,
            IsDefault = false,
            IsPrivate = false,
            CreatedAt = timeProvider.GetUtcNow()
        };

        db.Channels.Add(channel);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Room {Name} created.", name);
        return DtoMapper.ToChannelDto(channel);
    }

    /// <summary>
    /// Creates a private room as its owner's app set it up: under the id it
    /// chose, with the lookup value of the code it drew (the code stays with
    /// the app) and version 1 of the member list, signed with the owner's
    /// account identity, which names the owner and the code's invitation. The
    /// room never exists without that list.
    /// </summary>
    public Task<ChannelDto> CreatePrivateAsync(
        Guid ownerId,
        PrivateRoomCreateRequest request,
        CancellationToken cancellationToken) =>
        SerializedAsync(() => CreatePrivateCoreAsync(ownerId, request, cancellationToken), cancellationToken);

    private async Task<ChannelDto> CreatePrivateCoreAsync(
        Guid ownerId,
        PrivateRoomCreateRequest request,
        CancellationToken cancellationToken)
    {
        var (name, topic) = Validate(request.Name, request.Topic, _limits);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // A room's name and topic are shown to everyone the owner adds: a
        // muted member could otherwise keep writing to others through them.
        await ChatService.EnsureNotMutedAsync(db, ownerId, timeProvider.GetUtcNow(), cancellationToken);
        // Unique among the owner's own private rooms only: a server-wide check
        // told anyone that somebody's private room carried this name.
        if (await db.Channels.AnyAsync(x => x.IsPrivate && x.OwnerId == ownerId && x.Name == name, cancellationToken))
        {
            throw new ChatException("channel_name_taken", "A room with this name already exists.");
        }

        if (!await db.Users.AnyAsync(user => user.Id == ownerId, cancellationToken))
        {
            throw new ChatException("unauthorized", "Unknown user.");
        }

        // Every room costs list entries, presence fan-out and (with a screen
        // share) frame memory; one member should not be able to mint them
        // without end.
        if (await db.Channels.CountAsync(x => x.IsPrivate && x.OwnerId == ownerId, cancellationToken) >= MaxPrivateRoomsPerOwner)
        {
            throw new ChatException("private_room_limit", "You own too many private rooms. Delete one first.");
        }

        // The owner's app chose the id: it signed the list for this room.
        if (request.ChannelId == Guid.Empty ||
            await db.Channels.AnyAsync(item => item.Id == request.ChannelId, cancellationToken))
        {
            throw new ChatException("channel_id_invalid", "Choose another id for the room.");
        }

        // The members' apps check the list with the owner's account identity;
        // one the server could not check would only fail there.
        var identityKey = await IdentityKeyAsync(db, ownerId, cancellationToken);
        var list = request.MemberList;
        if (!RoomMemberListCrypto.Verify(identityKey, request.ChannelId, ownerId, list) ||
            list.Version != 1 ||
            list.MemberIds is not [var onlyMember] || onlyMember != ownerId ||
            list.Tickets.Count != 1 ||
            list.Excluded.Count != 0)
        {
            throw new ChatException(
                "member_list_invalid",
                "A new room needs the first member list, signed by its owner: the owner and one invitation.");
        }

        var codeHash = await FreeCodeHashAsync(db, request.ChannelId, request.CodeLookup, cancellationToken);
        var position = await db.Channels.MaxAsync(x => (int?)x.Position, cancellationToken) ?? -1;
        var channel = new Channel
        {
            Id = request.ChannelId,
            Name = name,
            Topic = topic,
            Position = position + 1,
            IsDefault = false,
            IsPrivate = true,
            OwnerId = ownerId,
            JoinCodeHash = codeHash,
            SignedMemberList = RoomMemberListService.Serialize(list),
            CreatedAt = timeProvider.GetUtcNow()
        };
        channel.Members.Add(new ChannelMember
        {
            ChannelId = channel.Id,
            UserId = ownerId,
            JoinedAt = timeProvider.GetUtcNow()
        });

        db.Channels.Add(channel);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Private room {Name} created by {OwnerId}.", name, ownerId);
        return DtoMapper.ToChannelDto(channel);
    }

    /// <summary>
    /// Joins the private room the code's lookup value leads to. The proof
    /// (<see cref="RoomInviteCrypto.ProveJoin"/>) must hold for the caller and
    /// one of the invitations the owner signed; it is kept with the
    /// membership, and the members' apps count the caller in by it without
    /// anybody confirming. Joining again as a member renews the proof.
    /// </summary>
    public Task<ChannelDto> JoinPrivateAsync(
        Guid userId,
        JoinPrivateRoomRequest request,
        CancellationToken cancellationToken) =>
        SerializedAsync(() => JoinPrivateCoreAsync(userId, request, cancellationToken), cancellationToken);

    private async Task<ChannelDto> JoinPrivateCoreAsync(
        Guid userId,
        JoinPrivateRoomRequest request,
        CancellationToken cancellationToken)
    {
        if (!RoomInviteCrypto.IsLookup(request.CodeLookup))
        {
            throw new ChatException("room_code_invalid", "Invalid room code.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var hash = HashLookup(request.CodeLookup);
        var channel = await db.Channels
            .Include(item => item.Members)
            .FirstOrDefaultAsync(item => item.IsPrivate && item.JoinCodeHash == hash, cancellationToken)
            ?? throw new ChatException("room_code_invalid", "Invalid room code.");
        var list = RoomMemberListService.Parse(channel.SignedMemberList)
                   ?? throw new ChatException("room_code_invalid", "Invalid room code.");

        // Removed by the owner: on the server, and in the owner's list, which
        // the members' apps go by even if the server let them back.
        if (list.Excluded.Contains(userId) ||
            await db.ChannelRemovals.AnyAsync(
                removal => removal.ChannelId == channel.Id && removal.UserId == userId,
                cancellationToken))
        {
            throw new ChatException(
                "room_removed",
                "The owner removed you from this room. Only the owner can add you again.",
                StatusCodes.Status403Forbidden);
        }

        var ticket = list.Tickets.FirstOrDefault(item => RoomInviteCrypto.VerifyJoin(item, userId, request.Proof))
                     ?? throw new ChatException("room_proof_invalid", "The proof does not hold for this room's code.");

        var member = channel.Members.FirstOrDefault(item => item.UserId == userId);
        if (member is null)
        {
            if (channel.Members.Count >= 64)
            {
                throw new ChatException("room_full", "This private room is full.");
            }

            member = new ChannelMember
            {
                ChannelId = channel.Id,
                UserId = userId,
                JoinedAt = timeProvider.GetUtcNow()
            };
            channel.Members.Add(member);
        }

        member.JoinTicket = ticket;
        member.JoinProof = request.Proof;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("User {UserId} joined private room {ChannelId} with its code.", userId, channel.Id);
        }
        catch (DbUpdateException)
        {
            // A concurrent change of the same membership won; the member is
            // in the room either way, so return it as it is.
            db.ChangeTracker.Clear();
            var current = await db.Channels.AsNoTracking()
                .Include(item => item.Members)
                .FirstOrDefaultAsync(item => item.Id == channel.Id, cancellationToken);
            if (current is null || current.Members.All(item => item.UserId != userId))
            {
                throw;
            }

            return DtoMapper.ToChannelDto(current);
        }

        return DtoMapper.ToChannelDto(channel);
    }

    public async Task<bool> CanAccessAsync(Guid userId, Guid channelId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new { item.IsPrivate })
            .FirstOrDefaultAsync(cancellationToken);
        if (channel is null)
        {
            return false;
        }

        if (!channel.IsPrivate)
        {
            return true;
        }

        return await db.ChannelMembers.AnyAsync(
            member => member.ChannelId == channelId && member.UserId == userId,
            cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelMemberDto>> GetMembersAsync(
        Guid actorId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate)
        {
            throw new ChatException("not_private_room", "This is not a private room.");
        }

        if (channel.OwnerId != actorId &&
            !await db.ChannelMembers.AnyAsync(
                member => member.ChannelId == channelId && member.UserId == actorId,
                cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        var members = await db.ChannelMembers
            .AsNoTracking()
            .Include(member => member.User)
            .Where(member => member.ChannelId == channelId)
            .OrderByDescending(member => member.UserId == channel.OwnerId)
            .ThenBy(member => member.User.DisplayName)
            .ToListAsync(cancellationToken);

        return members.Select(member => new ChannelMemberDto(
            member.UserId,
            member.User.Username,
            member.User.DisplayName,
            member.User.Role,
            member.User.Accent,
            member.User.Status,
            presence.IsOnline(member.UserId),
            member.JoinedAt,
            member.UserId == channel.OwnerId)).ToArray();
    }

    /// <summary>
    /// Adds a member to the owner's private room. False when the target was
    /// a member already: nothing changed, and nobody is to be told.
    /// </summary>
    public Task<bool> AddMemberAsync(
        Guid actorId,
        Guid channelId,
        Guid targetId,
        CancellationToken cancellationToken) =>
        SerializedAsync(() => AddMemberCoreAsync(actorId, channelId, targetId, cancellationToken), cancellationToken);

    private async Task<bool> AddMemberCoreAsync(
        Guid actorId,
        Guid channelId,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels
            .Include(item => item.Members)
            .FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate)
        {
            throw new ChatException("not_private_room", "This is not a private room.");
        }

        if (channel.OwnerId != actorId)
        {
            throw new ChatException("forbidden", "Only the room owner can invite members.");
        }

        // Adding someone puts the room, with its name and topic, into their
        // list and notifies them.
        await ChatService.EnsureNotMutedAsync(db, actorId, timeProvider.GetUtcNow(), cancellationToken);

        var target = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
            ?? throw new ChatException("user_not_found", "User not found.");
        if (target.BannedAt is not null)
        {
            throw new ChatException("user_not_found", "User not found.");
        }

        if (channel.Members.Any(member => member.UserId == targetId))
        {
            return false;
        }

        if (channel.Members.Count >= 64)
        {
            throw new ChatException("room_full", "This private room is full.");
        }

        channel.Members.Add(new ChannelMember
        {
            ChannelId = channel.Id,
            UserId = targetId,
            JoinedAt = timeProvider.GetUtcNow()
        });

        // Adding someone the owner removed before lifts the removal.
        db.ChannelRemovals.RemoveRange(await db.ChannelRemovals
            .Where(removal => removal.ChannelId == channel.Id && removal.UserId == targetId)
            .ToListAsync(cancellationToken));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Concurrent duplicate invite: the unique member key already holds
            // the target, which is the desired idempotent outcome.
            db.ChangeTracker.Clear();
            var exists = await db.ChannelMembers.AsNoTracking().AnyAsync(
                item => item.ChannelId == channelId && item.UserId == targetId,
                cancellationToken);
            if (!exists)
            {
                throw;
            }
        }
        logger.LogInformation("User {TargetId} added to private room {ChannelId} by owner {ActorId}.",
            targetId, channelId, actorId);
        return true;
    }

    /// <summary>
    /// Removes a member (the owner removing someone, or a member leaving).
    /// False when the target was no member: an owner's removal is still
    /// recorded, so the join code does not let them in, but nothing changed
    /// for the target and nobody is to be told.
    /// </summary>
    public Task<bool> RemoveMemberAsync(
        Guid actorId,
        Guid channelId,
        Guid targetId,
        CancellationToken cancellationToken) =>
        SerializedAsync(() => RemoveMemberCoreAsync(actorId, channelId, targetId, cancellationToken), cancellationToken);

    private async Task<bool> RemoveMemberCoreAsync(
        Guid actorId,
        Guid channelId,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
                      ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate)
        {
            throw new ChatException("not_private_room", "This is not a private room.");
        }

        if (channel.OwnerId == targetId)
        {
            throw new ChatException("owner_cannot_leave", "The owner cannot leave the room.");
        }

        if (channel.OwnerId != actorId && actorId != targetId)
        {
            throw new ChatException("forbidden", "You cannot remove this member.");
        }

        var member = await db.ChannelMembers.FirstOrDefaultAsync(
            item => item.ChannelId == channelId && item.UserId == targetId,
            cancellationToken);

        // Removed by the owner (not leaving on their own): the join code no
        // longer lets them back in. Recorded even when they had already left,
        // so leaving first does not dodge it.
        var removedByOwner = actorId != targetId;
        if (member is null &&
            (!removedByOwner || !await db.Users.AnyAsync(user => user.Id == targetId, cancellationToken)))
        {
            return false;
        }

        if (removedByOwner &&
            !await db.ChannelRemovals.AnyAsync(
                removal => removal.ChannelId == channelId && removal.UserId == targetId,
                cancellationToken))
        {
            db.ChannelRemovals.Add(new ChannelRemoval
            {
                ChannelId = channelId,
                UserId = targetId,
                RemovedAt = timeProvider.GetUtcNow()
            });
        }

        if (member is not null)
        {
            db.ChannelMembers.Remove(member);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (removedByOwner)
        {
            // A concurrent removal recorded it first; the member row is gone
            // either way.
            db.ChangeTracker.Clear();
            await db.ChannelMembers
                .Where(item => item.ChannelId == channelId && item.UserId == targetId)
                .ExecuteDeleteAsync(cancellationToken);
        }
        logger.LogInformation("User {TargetId} removed from private room {ChannelId} by {ActorId}.",
            targetId, channelId, actorId);
        return member is not null;
    }

    /// <summary>
    /// Stores the disappearing-message timer the owner of a private room set
    /// and signed (<see cref="DisappearingTimers.Accept"/>), and keeps the
    /// change in the room's history in the same transaction. Messages sent
    /// from now on disappear that long after they were sent; those sent
    /// before keep their time. Returns the change and the members, whose
    /// devices are told.
    /// </summary>
    public async Task<DisappearingTimerChange> SetTimerAsync(
        Guid actorId,
        Guid channelId,
        DisappearingTimerDto? timer,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new { item.IsPrivate, item.OwnerId, item.TimerSetAt })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.", StatusCodes.Status404NotFound);

        // Everyone reads a public room, now and later: nothing there can
        // disappear for everyone.
        if (!channel.IsPrivate)
        {
            throw new ChatException("timer_private_only", "Only private rooms have a disappearing-message timer.");
        }

        if (channel.OwnerId != actorId)
        {
            // Who is no member learns nothing about the room.
            var member = await db.ChannelMembers.AsNoTracking().AnyAsync(
                item => item.ChannelId == channelId && item.UserId == actorId,
                cancellationToken);
            throw member
                ? new ChatException("forbidden", "Only the room owner sets the timer.", StatusCodes.Status403Forbidden)
                : new ChatException("channel_not_found", "Channel not found.", StatusCodes.Status404NotFound);
        }

        // Every member sees the change in the room.
        var now = timeProvider.GetUtcNow();
        await ChatService.EnsureNotMutedAsync(db, actorId, now, cancellationToken);
        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == actorId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);
        var accepted = DisappearingTimers.Accept(timer, actorId, identityKey, channelId, isWhisper: false, channel.TimerSetAt, now);

        // Only over an earlier setting, also when two arrive at once.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var stored = await db.Channels
                .Where(item => item.Id == channelId &&
                               item.IsPrivate &&
                               item.OwnerId == actorId &&
                               (item.TimerSetAt == null || item.TimerSetAt < accepted.SetAt))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.TimerSeconds, accepted.Seconds)
                        .SetProperty(item => item.TimerSetBy, (Guid?)actorId)
                        .SetProperty(item => item.TimerSetAt, (DateTimeOffset?)accepted.SetAt)
                        .SetProperty(item => item.TimerSignature, accepted.Signature),
                    cancellationToken);
            if (stored == 0)
            {
                if (!await db.Channels.AnyAsync(item => item.Id == channelId, cancellationToken))
                {
                    throw new ChatException("channel_not_found", "Channel not found.", StatusCodes.Status404NotFound);
                }

                throw DisappearingTimers.Outdated();
            }

            db.TimerChanges.Add(DisappearingTimers.Record(accepted, channelId: channelId));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var members = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.ChannelId == channelId)
            .Select(member => member.UserId)
            .ToListAsync(cancellationToken);
        logger.LogInformation(
            "Disappearing-message timer of private room {ChannelId} set to {Seconds} s by its owner {OwnerId}.",
            channelId,
            accepted.Seconds,
            actorId);
        return new DisappearingTimerChange(new DisappearingTimerChangedDto(channelId, false, accepted), members);
    }

    /// <summary>
    /// The newest changes of a room's timer, oldest first
    /// (<see cref="DisappearingTimers.LoadChangesAsync"/>). Who reads the
    /// room's messages reads them: in a private room its members. A public
    /// room has no timer and so no changes.
    /// </summary>
    public async Task<IReadOnlyList<DisappearingTimerChangeDto>> GetTimerChangesAsync(
        Guid userId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new { item.IsPrivate })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.", StatusCodes.Status404NotFound);
        if (channel.IsPrivate && !await db.ChannelMembers.AsNoTracking().AnyAsync(
                member => member.ChannelId == channelId && member.UserId == userId,
                cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.", StatusCodes.Status403Forbidden);
        }

        return await DisappearingTimers.LoadChangesAsync(
            db,
            db.TimerChanges.Where(change => change.ChannelId == channelId),
            cancellationToken);
    }

    /// <summary>
    /// Replaces a private room's code: the lookup value of the new one and a
    /// newer list, signed by the owner, that names its invitation. The proofs
    /// made for the old code are dropped, so the owner's app has to name
    /// everyone who is a member by one of them (or exclude them); otherwise
    /// the room changed since the app looked (<c>member_list_outdated</c>),
    /// and it signs again.
    /// </summary>
    public Task RotateJoinCodeAsync(
        Guid actorId,
        Guid channelId,
        RotateRoomCodeRequest request,
        CancellationToken cancellationToken) =>
        SerializedAsync(() => RotateJoinCodeCoreAsync(actorId, channelId, request, cancellationToken), cancellationToken);

    private async Task RotateJoinCodeCoreAsync(
        Guid actorId,
        Guid channelId,
        RotateRoomCodeRequest request,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels
            .Include(item => item.Members)
            .FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate || channel.OwnerId != actorId)
        {
            throw new ChatException("forbidden", "Only the room owner can rotate the code.");
        }

        var identityKey = await IdentityKeyAsync(db, actorId, cancellationToken);
        var list = request.MemberList;
        if (!RoomMemberListCrypto.Verify(identityKey, channelId, actorId, list) || list.Tickets.Count == 0)
        {
            throw new ChatException("member_list_invalid", "The new code needs a member list, signed by the owner, that names its invitation.");
        }

        var current = RoomMemberListService.Parse(channel.SignedMemberList);
        if (current is not null)
        {
            if (list.Version <= current.Version)
            {
                throw RoomMemberListService.Outdated();
            }

            // Whoever is in the room by a proof for the old code keeps their
            // place only through the new list.
            var named = list.MemberIds.Concat(list.Excluded).ToHashSet();
            if (channel.Members.Any(member =>
                    !named.Contains(member.UserId) &&
                    !current.Excluded.Contains(member.UserId) &&
                    member.JoinTicket is { } ticket &&
                    current.Tickets.Contains(ticket, StringComparer.Ordinal) &&
                    RoomInviteCrypto.VerifyJoin(ticket, member.UserId, member.JoinProof)))
            {
                throw RoomMemberListService.Outdated();
            }
        }

        channel.JoinCodeHash = await FreeCodeHashAsync(db, channelId, request.CodeLookup, cancellationToken);
        channel.SignedMemberList = RoomMemberListService.Serialize(list);
        foreach (var member in channel.Members)
        {
            member.JoinTicket = null;
            member.JoinProof = null;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Code of private room {ChannelId} replaced by its owner {OwnerId}.", channelId, actorId);
    }

    public async Task<Guid> DeletePrivateAsync(
        Guid actorId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
                      ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate || channel.OwnerId != actorId)
        {
            throw new ChatException("forbidden", "Only the room owner can delete this room.");
        }

        db.Channels.Remove(channel);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Private room {ChannelId} deleted by owner {OwnerId}.", channelId, actorId);
        return channelId;
    }

    /// <summary>
    /// The private rooms among <paramref name="channelIds"/> that
    /// <paramref name="userId"/> is not a member of.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> GetHiddenChannelIdsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> channelIds,
        CancellationToken cancellationToken)
    {
        if (channelIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var hidden = await db.Channels.AsNoTracking()
            .Where(channel => channelIds.Contains(channel.Id) &&
                              channel.IsPrivate &&
                              !channel.Members.Any(member => member.UserId == userId))
            .Select(channel => channel.Id)
            .ToListAsync(cancellationToken);
        return hidden.ToHashSet();
    }

    public async Task<ChannelAudience?> GetAudienceAsync(Guid channelId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new { item.Id, item.IsPrivate })
            .FirstOrDefaultAsync(cancellationToken);
        if (channel is null)
        {
            return null;
        }

        if (!channel.IsPrivate)
        {
            return new ChannelAudience(channel.Id, false, []);
        }

        var members = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.ChannelId == channelId)
            .Select(member => member.UserId)
            .ToListAsync(cancellationToken);
        return new ChannelAudience(channel.Id, true, members);
    }

    public async Task<ChannelDto> UpdateAsync(
        Guid channelId,
        UpdateChannelRequest request,
        CancellationToken cancellationToken)
    {
        var (name, topic) = Validate(request.Name, request.Topic, _limits);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.FirstOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                      ?? throw new ChatException("channel_not_found", "Channel not found.");

        var taken = channel.IsPrivate
            ? await db.Channels.AnyAsync(
                x => x.Id != channelId && x.IsPrivate && x.OwnerId == channel.OwnerId && x.Name == name,
                cancellationToken)
            : await db.Channels.AnyAsync(x => x.Id != channelId && !x.IsPrivate && x.Name == name, cancellationToken);
        if (taken)
        {
            throw new ChatException("channel_name_taken", "A room with this name already exists.");
        }

        channel.Name = name;
        channel.Topic = topic;
        channel.Position = Math.Clamp(request.Position, 0, 10_000);
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.ToChannelDto(channel);
    }

    public async Task<Guid> DeleteAsync(Guid channelId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.FirstOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                      ?? throw new ChatException("channel_not_found", "Channel not found.");

        // Private rooms do not count: without a public room, new members
        // would find an empty room list (the defaults are only seeded into
        // an empty database).
        if (!channel.IsPrivate && await db.Channels.CountAsync(x => !x.IsPrivate, cancellationToken) <= 1)
        {
            throw new ChatException("last_channel", "The last room cannot be deleted.");
        }

        db.Channels.Remove(channel);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Room {Name} deleted.", channel.Name);
        return channel.Id;
    }

    private static (string Name, string Topic) Validate(
        string? rawName,
        string? rawTopic,
        InfernoLimits limits)
    {
        var name = ChatText.NormalizeSingleLine(rawName);
        if (name.Length < limits.ChannelNameMinLength || name.Length > limits.ChannelNameMaxLength)
        {
            throw new ChatException("channel_name_invalid", "The room name has an invalid length.");
        }

        foreach (var rune in name.EnumerateRunes())
        {
            if (System.Text.Rune.IsControl(rune) || rune.Value is '/' or '\\')
            {
                throw new ChatException("channel_name_invalid", "The room name contains invalid characters.");
            }
        }

        var topic = ChatText.NormalizeSingleLine(rawTopic);
        if (topic.Length > limits.ChannelTopicMaxLength)
        {
            throw new ChatException("channel_topic_invalid", "The room topic is too long.");
        }

        return (name, topic);
    }

    /// <summary>The owner's account identity, which signs the room's member list.</summary>
    private static async Task<string> IdentityKeyAsync(InfernoDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken)
        ?? throw new ChatException("identity_missing", "The account has no identity yet: set up encryption on a device first.");

    /// <summary>What the room is found by: the hash of its code's lookup value, which no other room may have.</summary>
    private static async Task<byte[]> FreeCodeHashAsync(
        InfernoDbContext db,
        Guid channelId,
        string? lookup,
        CancellationToken cancellationToken)
    {
        if (!RoomInviteCrypto.IsLookup(lookup))
        {
            throw new ChatException("room_code_invalid", "Invalid room code.");
        }

        var hash = HashLookup(lookup!);
        if (await db.Channels.AnyAsync(item => item.Id != channelId && item.JoinCodeHash == hash, cancellationToken))
        {
            throw new ChatException("room_code_taken", "Another room has this code. Draw a new one.");
        }

        return hash;
    }

    private static byte[] HashLookup(string lookup) =>
        SHA256.HashData(Convert.FromBase64String(lookup));
}
