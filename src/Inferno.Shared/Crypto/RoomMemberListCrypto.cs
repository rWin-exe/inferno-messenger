using System.Text;
using Inferno.Shared.Contracts;

namespace Inferno.Shared.Crypto;

/// <summary>
/// The member list of a private room, signed by the room owner's account
/// identity (<see cref="AccountIdentityCrypto"/>) from the moment the room
/// exists. It names
/// <list type="bullet">
/// <item>the members the owner took in themselves,</item>
/// <item>the room's invitations (<see cref="RoomInviteCrypto"/>): whoever
/// proves the code of one is a member as well, without anyone confirming
/// them, and</item>
/// <item>the accounts the owner removed: no proof brings them back.</item>
/// </list>
/// Members encrypt only to accounts this gives (<see cref="EffectiveMembers"/>),
/// so a member the server adds on its own gets no copies; a version that
/// only grows keeps an older list (with someone since removed) from being
/// played back.
/// </summary>
public static class RoomMemberListCrypto
{
    public const int MaxMembers = 1000;

    /// <summary>The current invitation and, briefly, the one before (a code is replaced).</summary>
    public const int MaxTickets = 2;

    private const string Purpose = "room-members-v2";

    public static SignedMemberListDto Sign(
        string identityPrivateKey,
        Guid channelId,
        Guid ownerId,
        long version,
        DateTimeOffset signedAt,
        IEnumerable<Guid> memberIds,
        IEnumerable<string> tickets,
        IEnumerable<Guid> excluded)
    {
        var members = Normalize(memberIds, ownerId);
        var invitations = NormalizeTickets(tickets);
        var removed = NormalizeExcluded(excluded, members, ownerId);
        if (members.Count > MaxMembers || removed.Count > MaxMembers)
        {
            throw new E2eeException("The member list is too long.", E2eeErrorCodes.MemberListTooLong);
        }

        if (invitations.Count > MaxTickets || !invitations.All(RoomInviteCrypto.IsTicket))
        {
            throw new ArgumentException("A room has at most two invitations.", nameof(tickets));
        }

        var signedAtMs = signedAt.ToUnixTimeMilliseconds();
        return new SignedMemberListDto(
            version,
            members,
            DateTimeOffset.FromUnixTimeMilliseconds(signedAtMs),
            AccountIdentityCrypto.Sign(
                identityPrivateKey,
                Purpose,
                Statement(channelId, ownerId, version, signedAtMs, members, invitations, removed)),
            invitations,
            removed);
    }

    /// <summary>True when the owner's identity key signed exactly this list for this room.</summary>
    public static bool Verify(string? ownerIdentityKey, Guid channelId, Guid ownerId, SignedMemberListDto? list)
    {
        if (string.IsNullOrWhiteSpace(ownerIdentityKey) ||
            list is null ||
            list.Version <= 0 ||
            list.MemberIds is null ||
            list.MemberIds.Count is 0 or > MaxMembers ||
            list.Tickets is null ||
            list.Tickets.Count > MaxTickets ||
            list.Excluded is null ||
            list.Excluded.Count > MaxMembers ||
            list.Signature?.Length != AccountIdentityCrypto.SignatureLength)
        {
            return false;
        }

        // Only the canonical form (sorted, without duplicates, owner among
        // the members and never removed, nobody both) is ever signed.
        var members = Normalize(list.MemberIds, ownerId);
        var tickets = NormalizeTickets(list.Tickets);
        var excluded = NormalizeExcluded(list.Excluded, members, ownerId);
        if (!members.SequenceEqual(list.MemberIds) ||
            !tickets.SequenceEqual(list.Tickets, StringComparer.Ordinal) ||
            !excluded.SequenceEqual(list.Excluded) ||
            !tickets.All(RoomInviteCrypto.IsTicket))
        {
            return false;
        }

        return AccountIdentityCrypto.Verify(
            ownerIdentityKey,
            list.Signature,
            Purpose,
            Statement(channelId, ownerId, list.Version, list.SignedAt.ToUnixTimeMilliseconds(), members, tickets, excluded));
    }

    /// <summary>
    /// Who belongs to the room by a (verified) list: the members it names and
    /// everyone with a valid proof for one of its invitations, without the
    /// accounts it removed.
    /// </summary>
    public static IReadOnlySet<Guid> EffectiveMembers(SignedMemberListDto list, IEnumerable<RoomJoinProofDto> joins)
    {
        var excluded = list.Excluded.ToHashSet();
        var tickets = list.Tickets.ToHashSet(StringComparer.Ordinal);
        var members = list.MemberIds.ToHashSet();
        foreach (var join in joins)
        {
            if (!excluded.Contains(join.UserId) &&
                tickets.Contains(join.Ticket) &&
                RoomInviteCrypto.VerifyJoin(join.Ticket, join.UserId, join.Proof))
            {
                members.Add(join.UserId);
            }
        }

        return members;
    }

    /// <summary>Sorted, without duplicates or empty ids, the owner included.</summary>
    public static IReadOnlyList<Guid> Normalize(IEnumerable<Guid> memberIds, Guid ownerId) =>
        memberIds
            .Append(ownerId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

    private static IReadOnlyList<string> NormalizeTickets(IEnumerable<string> tickets) =>
        tickets.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Sorted, without duplicates, the owner and the named members left out.</summary>
    private static IReadOnlyList<Guid> NormalizeExcluded(IEnumerable<Guid> excluded, IReadOnlyList<Guid> members, Guid ownerId) =>
        excluded
            .Where(id => id != Guid.Empty && id != ownerId && !members.Contains(id))
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

    private static byte[] Statement(
        Guid channelId,
        Guid ownerId,
        long version,
        long signedAtMs,
        IReadOnlyList<Guid> members,
        IReadOnlyList<string> tickets,
        IReadOnlyList<Guid> excluded) =>
        Encoding.UTF8.GetBytes(
            $"{channelId:N}\n{ownerId:N}\n{version}\n{signedAtMs}\n" +
            $"{string.Join(',', members.Select(id => id.ToString("N")))}\n" +
            $"{string.Join(',', tickets)}\n" +
            $"{string.Join(',', excluded.Select(id => id.ToString("N")))}");
}
