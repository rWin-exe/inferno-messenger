using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The owner of a private room signs its member list with the account
/// identity; members encrypt only to the accounts it names and to those who
/// proved the room's code, without the ones it excludes.
/// </summary>
public sealed class RoomMemberListTests : IDisposable
{
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly Guid Owner = Guid.Parse("10000000-0000-0000-0000-000000000000");
    private static readonly Guid Member = Guid.Parse("20000000-0000-0000-0000-000000000000");
    private static readonly Guid Ghost = Guid.Parse("30000000-0000-0000-0000-000000000000");
    private static readonly Guid Joiner = Guid.Parse("40000000-0000-0000-0000-000000000000");

    private readonly E2eeKeyPair _identity = AccountIdentityCrypto.Generate();
    private readonly SqliteTestFactory _factory = new();
    private readonly byte[] _secret = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;

    private string Ticket => RoomInviteCrypto.Ticket(_secret);

    [Fact]
    public void A_signature_covers_room_owner_version_and_exactly_the_members()
    {
        var list = Sign(3, [Member, Member]);

        Assert.Equal(RoomMemberListCrypto.Normalize([Member], Owner), list.MemberIds);
        Assert.True(RoomMemberListCrypto.Verify(_identity.PublicKey, Room, Owner, list));
        Assert.False(RoomMemberListCrypto.Verify(_identity.PublicKey, Guid.NewGuid(), Owner, list));
        Assert.False(RoomMemberListCrypto.Verify(_identity.PublicKey, Room, Member, list));
        Assert.False(RoomMemberListCrypto.Verify(AccountIdentityCrypto.Generate().PublicKey, Room, Owner, list));
        Assert.False(RoomMemberListCrypto.Verify(_identity.PublicKey, Room, Owner, list with { Version = 4 }));
        Assert.False(RoomMemberListCrypto.Verify(_identity.PublicKey, Room, Owner, list with { MemberIds = [.. list.MemberIds, Ghost] }));
        Assert.False(RoomMemberListCrypto.Verify(_identity.PublicKey, Room, Owner, list with { MemberIds = [.. list.MemberIds.Reverse()] }));
    }

    [Fact]
    public void The_named_members_and_who_proved_the_code_count_and_a_room_without_a_list_does_not_encrypt()
    {
        var list = Sign(1, [Member]);
        var pinned = DeviceKeyLedger.IdentityPinOf(_identity.PublicKey);
        RoomJoinProofDto[] joins =
        [
            new(Joiner, Ticket, RoomInviteCrypto.ProveJoin(_secret, Joiner)),

            // The server added the ghost and hands over the joiner's proof.
            new(Ghost, Ticket, RoomInviteCrypto.ProveJoin(_secret, Joiner))
        ];

        var verified = E2eeService.EvaluateRoomMemberList(new RoomMembershipDto(list, joins), Room, Owner, _identity.PublicKey, pinned, null);
        Assert.Equal(RoomMemberListState.Verified, verified.State);
        Assert.Equal(new HashSet<Guid> { Owner, Member, Joiner }, verified.Members.ToHashSet());

        // No list: nobody may say who gets copies but the server, so nothing
        // is sent.
        var missing = E2eeService.EvaluateRoomMemberList(null, Room, Owner, _identity.PublicKey, pinned, null);
        Assert.Equal(RoomMemberListState.Invalid, missing.State);
        Assert.Equal("Die Mitgliederliste dieses Raums fehlt.", missing.Problem);
        Assert.Empty(missing.Members);
    }

    [Fact]
    public void A_member_the_owner_removed_does_not_count_with_the_code()
    {
        var list = Sign(2, [Member], excluded: [Joiner]);
        var joins = new[] { new RoomJoinProofDto(Joiner, Ticket, RoomInviteCrypto.ProveJoin(_secret, Joiner)) };

        var result = E2eeService.EvaluateRoomMemberList(new RoomMembershipDto(list, joins), Room, Owner, _identity.PublicKey, null, null);

        Assert.Equal(RoomMemberListState.Verified, result.State);
        Assert.DoesNotContain(Joiner, result.Members);
    }

    [Fact]
    public void What_the_server_cannot_change_without_being_noticed()
    {
        var pinned = DeviceKeyLedger.IdentityPinOf(_identity.PublicKey);
        var first = Sign(1, [Member, Ghost]);
        var second = Sign(2, [Member], excluded: [Ghost]);
        var seen = E2eeService.RememberedValue(Owner, second);

        RoomMemberListState State(SignedMemberListDto? list, Guid owner, string identity, string? pin) =>
            E2eeService.EvaluateRoomMemberList(list is null ? null : new RoomMembershipDto(list, []), Room, owner, identity, pin, seen).State;

        // Playing back the list from before the ghost was removed.
        Assert.Equal(RoomMemberListState.Invalid, State(first, Owner, _identity.PublicKey, pinned));
        // Another list under the same version: other members, another
        // invitation, or nobody excluded.
        Assert.Equal(RoomMemberListState.Invalid, State(Sign(2, [Member, Ghost]), Owner, _identity.PublicKey, pinned));
        Assert.Equal(RoomMemberListState.Invalid, State(
            Sign(2, [Member], [RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!)], [Ghost]),
            Owner,
            _identity.PublicKey,
            pinned));
        Assert.Equal(RoomMemberListState.Invalid, State(Sign(2, [Member]), Owner, _identity.PublicKey, pinned));
        // Dropping the list.
        Assert.Equal(RoomMemberListState.Invalid, State(null, Owner, _identity.PublicKey, pinned));
        // Naming another owner, with its own identity and list.
        var ghostIdentity = AccountIdentityCrypto.Generate();
        var ghostList = RoomMemberListCrypto.Sign(ghostIdentity.PrivateKey, Room, Ghost, 3, DateTimeOffset.UtcNow, [Member], [Ticket], []);
        Assert.Equal(RoomMemberListState.Invalid, State(ghostList, Ghost, ghostIdentity.PublicKey, null));
        // Replacing the owner's identity key.
        Assert.Equal(RoomMemberListState.Invalid, State(ghostList with { }, Owner, ghostIdentity.PublicKey, pinned));

        // The same list again, or a newer one, is fine.
        Assert.Equal(RoomMemberListState.Verified, State(second, Owner, _identity.PublicKey, pinned));
        Assert.Equal(RoomMemberListState.Verified, State(Sign(3, [Member, Ghost]), Owner, _identity.PublicKey, pinned));
    }

    [Fact]
    public void The_owner_does_not_build_on_an_older_list_of_its_own()
    {
        // The owner removed the ghost in version 2. A server playing back
        // version 1 must not make it count again: taking another member in
        // on top of it would re-sign the ghost into the room.
        var first = Sign(1, [Member, Ghost]);
        var second = Sign(2, [Member], excluded: [Ghost]);
        var seen = E2eeService.RememberedValue(Owner, second);

        Assert.True(E2eeService.IsOlderThanRemembered(first, seen));
        Assert.True(E2eeService.IsOlderThanRemembered(Sign(2, [Member, Ghost]), seen));
        Assert.False(E2eeService.IsOlderThanRemembered(second, seen));
        Assert.False(E2eeService.IsOlderThanRemembered(Sign(3, [Member]), seen));
        // Nothing seen yet: any list is new.
        Assert.False(E2eeService.IsOlderThanRemembered(first, null));
    }

    [Fact]
    public async Task The_server_keeps_only_the_owners_newer_lists_with_the_same_invitations()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.AddRange(
                User(Owner, "owner", TestDevices.IdentityOf(Owner).PublicKey),
                User(Member, "member", TestDevices.IdentityOf(Member).PublicKey),
                User(Ghost, "ghost", null),
                User(Joiner, "joiner", null));
            await db.SaveChangesAsync();
        }

        var channels = new ChannelService(_factory, new PresenceService(), TimeProvider.System, NullLogger<ChannelService>.Instance);
        var (room, code) = await channels.CreatePrivateRoomAsync(Owner, "Bunker");
        var channelId = room.Id;
        await channels.AddMemberAsync(Owner, channelId, Member, CancellationToken.None);
        await channels.JoinPrivateRoomAsync(Joiner, code);
        var lists = new RoomMemberListService(_factory, channels);
        var ticket = TestRooms.TicketOf(code);

        // Every private room has its owner's list from the start, and the
        // members read the proofs with it.
        var start = await lists.GetAsync(Member, channelId, CancellationToken.None);
        Assert.NotNull(start);
        Assert.Equal(1, start.List.Version);
        Assert.Equal([ticket], start.List.Tickets);
        var proof = Assert.Single(start.Joins);
        Assert.Equal(Joiner, proof.UserId);
        Assert.Equal(new HashSet<Guid> { Owner, Joiner }, RoomMemberListCrypto.EffectiveMembers(start.List, start.Joins).ToHashSet());

        var second = TestRooms.Sign(Owner, channelId, 2, [Owner, Member], [ticket]);

        // Only the owner, with its identity's signature.
        await Assert.ThrowsAsync<ChatException>(() => lists.SetAsync(Member, channelId, second, CancellationToken.None));
        var forged = RoomMemberListCrypto.Sign(AccountIdentityCrypto.Generate().PrivateKey, channelId, Owner, 2, DateTimeOffset.UtcNow, [Member, Ghost], [ticket], []);
        Assert.Equal("member_list_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            lists.SetAsync(Owner, channelId, forged, CancellationToken.None))).Code);

        // Only a new code changes the invitations.
        var otherTicket = TestRooms.TicketOf(RoomInviteCrypto.NewCode());
        foreach (var tickets in new[] { Array.Empty<string>(), [otherTicket], [ticket, otherTicket] })
        {
            Assert.Equal("member_list_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
                lists.SetAsync(Owner, channelId, TestRooms.Sign(Owner, channelId, 2, [Owner, Member], tickets), CancellationToken.None))).Code);
        }

        await lists.SetAsync(Owner, channelId, second, CancellationToken.None);
        Assert.Equal(second.MemberIds, (await lists.GetAsync(Member, channelId, CancellationToken.None))!.List.MemberIds);

        // The version only grows.
        var again = TestRooms.Sign(Owner, channelId, 2, [Owner, Member, Ghost], [ticket]);
        Assert.Equal("member_list_outdated", (await Assert.ThrowsAsync<ChatException>(() =>
            lists.SetAsync(Owner, channelId, again, CancellationToken.None))).Code);

        // Outsiders do not read it.
        await Assert.ThrowsAsync<ChatException>(() => lists.GetAsync(Ghost, channelId, CancellationToken.None));
    }

    [Fact]
    public async Task An_account_the_owners_list_excludes_does_not_join_with_the_code()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.AddRange(User(Owner, "owner", TestDevices.IdentityOf(Owner).PublicKey), User(Joiner, "joiner", null));
            await db.SaveChangesAsync();
        }

        var channels = new ChannelService(_factory, new PresenceService(), TimeProvider.System, NullLogger<ChannelService>.Instance);
        var (room, code) = await channels.CreatePrivateRoomAsync(Owner, "Bunker");
        var lists = new RoomMemberListService(_factory, channels);

        // Excluded in the list alone, without a removal on the server.
        await lists.SetAsync(Owner, room.Id, TestRooms.Sign(Owner, room.Id, 2, [Owner], [TestRooms.TicketOf(code)], [Joiner]), CancellationToken.None);

        var refused = await Assert.ThrowsAsync<ChatException>(() => channels.JoinPrivateRoomAsync(Joiner, code));
        Assert.Equal("room_removed", refused.Code);
        Assert.False(await channels.CanAccessAsync(Joiner, room.Id, CancellationToken.None));
    }

    private SignedMemberListDto Sign(long version, Guid[] members, string[]? tickets = null, Guid[]? excluded = null) =>
        RoomMemberListCrypto.Sign(_identity.PrivateKey, Room, Owner, version, DateTimeOffset.UtcNow, members, tickets ?? [Ticket], excluded ?? []);

    private static User User(Guid id, string name, string? identity) => new()
    {
        Id = id,
        Username = name,
        DisplayName = name,
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow,
        IdentityPublicKey = identity
    };

    public void Dispose() => _factory.Dispose();
}
