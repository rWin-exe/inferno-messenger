using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Services;

/// <summary>
/// Keeps the member list the owner of a private room last signed and the
/// join proofs of its members. The server checks what it can (owner,
/// signature, a version that only grows, invitations that only a new code
/// changes) so that garbage is refused early; the members' apps check the
/// list and every proof again and are what makes it hold.
/// </summary>
public sealed class RoomMemberListService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    ChannelService channels)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The room's signed list and the proofs of its current members; null
    /// for a room without a list (a public room).
    /// </summary>
    public async Task<RoomMembershipDto?> GetAsync(Guid actorId, Guid channelId, CancellationToken cancellationToken)
    {
        if (!await channels.CanAccessAsync(actorId, channelId, cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var stored = await db.Channels.AsNoTracking()
            .Where(channel => channel.Id == channelId)
            .Select(channel => channel.SignedMemberList)
            .FirstOrDefaultAsync(cancellationToken);
        if (Parse(stored) is not { } list)
        {
            return null;
        }

        var joins = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.ChannelId == channelId && member.JoinTicket != null && member.JoinProof != null)
            .Select(member => new RoomJoinProofDto(member.UserId, member.JoinTicket!, member.JoinProof!))
            .ToListAsync(cancellationToken);
        return new RoomMembershipDto(list, joins);
    }

    /// <summary>
    /// Stores a list the owner signed anew (a member taken in or removed).
    /// Its invitations must be the stored ones: only a new code changes them
    /// (<see cref="ChannelService.RotateJoinCodeAsync"/>), together with the
    /// lookup value that leads to the room and the proofs made for them.
    /// </summary>
    public async Task SetAsync(Guid actorId, Guid channelId, SignedMemberListDto list, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking().FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
                      ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate || channel.OwnerId != actorId)
        {
            throw new ChatException("forbidden", "Only the owner of a private room signs its member list.");
        }

        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == actorId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);
        if (!RoomMemberListCrypto.Verify(identityKey, channelId, actorId, list))
        {
            throw new ChatException("member_list_invalid", "The member list signature does not hold.");
        }

        var current = Parse(channel.SignedMemberList);
        if (current is not null && list.Version <= current.Version)
        {
            throw Outdated();
        }

        if (!list.Tickets.SequenceEqual(current?.Tickets ?? [], StringComparer.Ordinal))
        {
            throw new ChatException("member_list_invalid", "Only a new room code changes the room's invitations.");
        }

        // Only over the list this was checked against: a new code stored in
        // the meantime (with its own list) is not overwritten.
        var stored = await db.Channels
            .Where(item => item.Id == channelId && item.SignedMemberList == channel.SignedMemberList)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.SignedMemberList, Serialize(list)),
                cancellationToken);
        if (stored == 0)
        {
            throw Outdated();
        }
    }

    internal static ChatException Outdated() =>
        new("member_list_outdated", "A newer member list is already stored.", StatusCodes.Status409Conflict);

    internal static string Serialize(SignedMemberListDto list) => JsonSerializer.Serialize(list, JsonOptions);

    internal static SignedMemberListDto? Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SignedMemberListDto>(stored, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
