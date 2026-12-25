using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class ChannelPrivateRoomTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _invited = Guid.NewGuid();
    private readonly Guid _outsider = Guid.NewGuid();

    public ChannelPrivateRoomTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(
            User(_owner, "owner"),
            User(_invited, "invited"),
            User(_outsider, "outsider"));
        db.SaveChanges();
    }

    [Fact]
    public async Task Private_room_names_reveal_nothing_about_other_members_rooms()
    {
        var service = CreateService();
        await service.CreateAsync(new CreateChannelRequest("Raid", "public"), CancellationToken.None);

        // A private room may share a public room's name and another owner's
        // private room name; the creator learns nothing about either.
        var mine = await service.CreatePrivateRoomAsync(_owner, "Raid", "x");
        var theirs = await service.CreatePrivateRoomAsync(_invited, "Raid", "y");
        Assert.NotEqual(mine.Room.Id, theirs.Room.Id);

        var ownDuplicate = await Assert.ThrowsAsync<ChatException>(() =>
            service.CreatePrivateRoomAsync(_owner, "raid", "z"));
        Assert.Equal("channel_name_taken", ownDuplicate.Code);
        var publicDuplicate = await Assert.ThrowsAsync<ChatException>(() =>
            service.CreateAsync(new CreateChannelRequest("RAID", "again"), CancellationToken.None));
        Assert.Equal("channel_name_taken", publicDuplicate.Code);
    }

    [Fact]
    public async Task An_owner_cannot_mint_private_rooms_without_end()
    {
        var service = CreateService();
        for (var index = 0; index < ChannelService.MaxPrivateRoomsPerOwner; index++)
        {
            await service.CreatePrivateRoomAsync(_owner, $"Room {index}");
        }

        var error = await Assert.ThrowsAsync<ChatException>(() =>
            service.CreatePrivateRoomAsync(_owner, "One too many"));
        Assert.Equal("private_room_limit", error.Code);
    }

    [Fact]
    public async Task The_last_public_room_stays_even_when_private_rooms_exist()
    {
        var service = CreateService();
        var lobby = await service.CreateAsync(new CreateChannelRequest("Lobby", string.Empty), CancellationToken.None);
        var (hideout, _) = await service.CreatePrivateRoomAsync(_owner, "Hideout");

        var error = await Assert.ThrowsAsync<ChatException>(() => service.DeleteAsync(lobby.Id, CancellationToken.None));
        Assert.Equal("last_channel", error.Code);
        Assert.Equal(hideout.Id, await service.DeleteAsync(hideout.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Membership_calls_say_whether_anything_changed()
    {
        var service = CreateService();
        var room = (await service.CreatePrivateRoomAsync(_owner, "Squad", "x")).Room.Id;

        // Only a real change is announced to the member's devices. Repeated
        // no-op calls used to make them reload their room list every time.
        Assert.True(await service.AddMemberAsync(_owner, room, _invited, CancellationToken.None));
        Assert.False(await service.AddMemberAsync(_owner, room, _invited, CancellationToken.None));

        Assert.False(await service.RemoveMemberAsync(_owner, room, _outsider, CancellationToken.None));
        Assert.True(await service.RemoveMemberAsync(_owner, room, _invited, CancellationToken.None));
        Assert.False(await service.RemoveMemberAsync(_owner, room, _invited, CancellationToken.None));
    }

    [Fact]
    public async Task A_muted_member_cannot_reach_others_through_private_rooms()
    {
        await using (var db = _factory.CreateDbContext())
        {
            var owner = await db.Users.FindAsync(_owner);
            owner!.MutedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var refused = await Assert.ThrowsAsync<ChatException>(() =>
            service.CreatePrivateRoomAsync(_owner, "Read this", "and this"));
        Assert.Equal("muted", refused.Code);

        // A room that existed before the mute: nobody can be added to it.
        var room = (await service.CreatePrivateRoomAsync(_invited, "Squad", "x")).Room.Id;
        await using (var db = _factory.CreateDbContext())
        {
            var invited = await db.Users.FindAsync(_invited);
            invited!.MutedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            await db.SaveChangesAsync();
        }

        refused = await Assert.ThrowsAsync<ChatException>(() =>
            service.AddMemberAsync(_invited, room, _outsider, CancellationToken.None));
        Assert.Equal("muted", refused.Code);
    }

    [Fact]
    public async Task Rooms_created_at_the_same_moment_respect_the_limit_and_the_unique_name()
    {
        var service = CreateService();

        // In parallel, every request read the same count and the same
        // "name is free".
        var sameName = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await service.CreatePrivateRoomAsync(_owner, "Twin", "x");
                return "created";
            }
            catch (ChatException exception)
            {
                return exception.Code;
            }
        }));
        Assert.Equal(1, sameName.Count(outcome => outcome == "created"));
        Assert.All(sameName.Where(outcome => outcome != "created"), outcome => Assert.Equal("channel_name_taken", outcome));

        var many = await Task.WhenAll(Enumerable.Range(0, ChannelService.MaxPrivateRoomsPerOwner + 10).Select(async index =>
        {
            try
            {
                await service.CreatePrivateRoomAsync(_owner, $"Room {index}", "x");
                return "created";
            }
            catch (ChatException exception)
            {
                return exception.Code;
            }
        }));
        await using var check = _factory.CreateDbContext();
        Assert.Equal(
            ChannelService.MaxPrivateRoomsPerOwner,
            check.Channels.Count(channel => channel.IsPrivate && channel.OwnerId == _owner));
        Assert.Contains("private_room_limit", many);
    }

    [Fact]
    public async Task A_room_exists_only_with_the_first_list_its_owner_signed()
    {
        var service = CreateService();
        var (good, _) = TestRooms.Create(_owner, "Bunker");
        var list = good.MemberList;
        var ticket = Assert.Single(list.Tickets);
        var otherTicket = TestRooms.TicketOf(RoomInviteCrypto.NewCode());

        async Task<string> RefusedAsync(PrivateRoomCreateRequest request, Guid? owner = null) =>
            (await Assert.ThrowsAsync<ChatException>(() =>
                service.CreatePrivateAsync(owner ?? _owner, request, CancellationToken.None))).Code;

        // Not the owner's identity, not for this room, not the first list, not
        // just the owner with one invitation.
        var forged = RoomMemberListCrypto.Sign(
            AccountIdentityCrypto.Generate().PrivateKey, good.ChannelId, _owner, 1, DateTimeOffset.UtcNow, [_owner], [ticket], []);
        Assert.Equal("member_list_invalid", await RefusedAsync(good with { MemberList = forged }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with { ChannelId = Guid.NewGuid() }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with { MemberList = list with { Version = 2 } }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with
        {
            MemberList = TestRooms.Sign(_owner, good.ChannelId, 2, [_owner], [ticket])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with
        {
            MemberList = TestRooms.Sign(_owner, good.ChannelId, 1, [_owner, _invited], [ticket])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with
        {
            MemberList = TestRooms.Sign(_owner, good.ChannelId, 1, [_owner], [])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with
        {
            MemberList = TestRooms.Sign(_owner, good.ChannelId, 1, [_owner], [ticket, otherTicket])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with
        {
            MemberList = TestRooms.Sign(_owner, good.ChannelId, 1, [_owner], [ticket], [_outsider])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(good with { MemberList = null! }));

        // The code's lookup value and the room's id.
        Assert.Equal("room_code_invalid", await RefusedAsync(good with { CodeLookup = "ABCD-EFGH-IJKL-MNOP-QRST-UVWX" }));
        Assert.Equal("channel_id_invalid", await RefusedAsync(good with { ChannelId = Guid.Empty }));

        // An account that has not set up encryption signs nothing.
        var newcomer = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            var user = User(newcomer, "newcomer");
            user.IdentityPublicKey = null;
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        Assert.Equal("identity_missing", await RefusedAsync(TestRooms.Create(newcomer, "Mine").Request, newcomer));

        var created = await service.CreatePrivateAsync(_owner, good, CancellationToken.None);
        Assert.Equal(good.ChannelId, created.Id);
        await using (var db = _factory.CreateDbContext())
        {
            var stored = await db.Channels.AsNoTracking().SingleAsync(channel => channel.Id == created.Id);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(good.CodeLookup)), stored.JoinCodeHash);
            Assert.True(RoomMemberListCrypto.Verify(
                TestDevices.IdentityOf(_owner).PublicKey,
                created.Id,
                _owner,
                System.Text.Json.JsonSerializer.Deserialize<SignedMemberListDto>(stored.SignedMemberList!, System.Text.Json.JsonSerializerOptions.Web)));
        }

        // The id is taken now, and so is the code: one code opens one room.
        Assert.Equal("channel_id_invalid", await RefusedAsync(TestRooms.Create(_owner, "Again").Request with { ChannelId = created.Id }));
        var (copy, _) = TestRooms.Create(_invited, "Copy");
        Assert.Equal("room_code_taken", await RefusedAsync(copy with { CodeLookup = good.CodeLookup }, _invited));
    }

    [Fact]
    public async Task Joining_takes_a_proof_of_the_code_for_the_joiners_own_account()
    {
        var service = CreateService();
        var (room, code) = await service.CreatePrivateRoomAsync(_owner, "Bunker");
        var secret = RoomInviteCrypto.Parse(code)!;
        var lookup = RoomInviteCrypto.Lookup(secret);

        // Somebody else's proof, and one made with another code.
        var borrowed = await Assert.ThrowsAsync<ChatException>(() => service.JoinPrivateAsync(
            _outsider,
            new JoinPrivateRoomRequest(lookup, RoomInviteCrypto.ProveJoin(secret, _invited)),
            CancellationToken.None));
        Assert.Equal("room_proof_invalid", borrowed.Code);
        var guessed = await Assert.ThrowsAsync<ChatException>(() => service.JoinPrivateAsync(
            _outsider,
            new JoinPrivateRoomRequest(lookup, RoomInviteCrypto.ProveJoin(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!, _outsider)),
            CancellationToken.None));
        Assert.Equal("room_proof_invalid", guessed.Code);
        Assert.False(await service.CanAccessAsync(_outsider, room.Id, CancellationToken.None));

        // The proof stays with the membership, for the members' apps to check.
        await service.JoinPrivateRoomAsync(_invited, code);
        await service.JoinPrivateRoomAsync(_invited, code);
        await using var db = _factory.CreateDbContext();
        var member = await db.ChannelMembers.AsNoTracking().SingleAsync(item => item.ChannelId == room.Id && item.UserId == _invited);
        Assert.Equal(TestRooms.TicketOf(code), member.JoinTicket);
        Assert.True(RoomInviteCrypto.VerifyJoin(member.JoinTicket, _invited, member.JoinProof));
        Assert.Null((await db.ChannelMembers.AsNoTracking().SingleAsync(item => item.ChannelId == room.Id && item.UserId == _owner)).JoinProof);
    }

    [Fact]
    public async Task A_new_code_needs_the_owner_a_newer_list_and_everyone_who_joined_with_the_old_one()
    {
        var service = CreateService();
        var (room, code) = await service.CreatePrivateRoomAsync(_owner, "Bunker");
        await service.JoinPrivateRoomAsync(_invited, code);

        async Task<string> RefusedAsync(Guid actor, RotateRoomCodeRequest request) =>
            (await Assert.ThrowsAsync<ChatException>(() =>
                service.RotateJoinCodeAsync(actor, room.Id, request, CancellationToken.None))).Code;

        // Only the owner; a member cannot, even with a list of their own.
        var byMember = TestRooms.Rotate(_invited, room.Id, 2, [_owner, _invited]).Request;
        Assert.Equal("forbidden", await RefusedAsync(_invited, byMember));

        // A list that is not newer, or that drops whoever joined with the code.
        Assert.Equal("member_list_outdated", await RefusedAsync(_owner, TestRooms.Rotate(_owner, room.Id, 1, [_owner, _invited]).Request));
        Assert.Equal("member_list_outdated", await RefusedAsync(_owner, TestRooms.Rotate(_owner, room.Id, 2, [_owner]).Request));
        var (good, newCode) = TestRooms.Rotate(_owner, room.Id, 2, [_owner, _invited]);
        Assert.Equal("member_list_invalid", await RefusedAsync(_owner, good with
        {
            MemberList = TestRooms.Sign(_owner, room.Id, 2, [_owner, _invited], [])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(_owner, good with { MemberList = byMember.MemberList }));

        await service.RotateJoinCodeAsync(_owner, room.Id, good, CancellationToken.None);

        // The proofs went with the old code; the list names the member now.
        await using (var db = _factory.CreateDbContext())
        {
            Assert.All(
                await db.ChannelMembers.AsNoTracking().Where(item => item.ChannelId == room.Id).ToListAsync(),
                member => Assert.Null(member.JoinProof));
        }

        Assert.Equal("room_code_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_outsider, code))).Code);
        await service.JoinPrivateRoomAsync(_outsider, newCode);
    }

    private ChannelService CreateService() => new(
        _factory,
        new PresenceService(),
        TimeProvider.System,
        NullLogger<ChannelService>.Instance);

    [Fact]
    public async Task PrivateRoom_RequiresJoinCode_AndFiltersLists()
    {
        var service = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);

        var (created, code) = await service.CreatePrivateRoomAsync(_owner, "Private Lobby", "Only squad");

        Assert.True(created.IsPrivate);
        Assert.Equal(_owner, created.OwnerId);
        Assert.Contains((await service.GetAllAsync(_owner, CancellationToken.None)), room => room.Id == created.Id);
        Assert.DoesNotContain((await service.GetAllAsync(_outsider, CancellationToken.None)), room => room.Id == created.Id);

        // A code of no room.
        var unknown = await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_invited, RoomInviteCrypto.NewCode()));
        Assert.Equal("room_code_invalid", unknown.Code);

        var joined = await service.JoinPrivateRoomAsync(_invited, code);
        Assert.Equal(created.Id, joined.Id);

        Assert.Contains((await service.GetAllAsync(_invited, CancellationToken.None)), room => room.Id == joined.Id);
        Assert.False(await service.CanAccessAsync(_outsider, joined.Id, CancellationToken.None));
        Assert.True(await service.CanAccessAsync(_invited, joined.Id, CancellationToken.None));

        var audience = await service.GetAudienceAsync(joined.Id, CancellationToken.None);
        Assert.NotNull(audience);
        Assert.True(audience!.IsPrivate);
        Assert.Contains(_owner, audience.MemberIds);
        Assert.Contains(_invited, audience.MemberIds);
        Assert.DoesNotContain(_outsider, audience.MemberIds);
    }

    [Fact]
    public async Task PublicRoom_IsAccessibleToAll()
    {
        var service = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);
        var channel = await service.CreateAsync(new CreateChannelRequest("Public", "For all"), CancellationToken.None);

        Assert.True(await service.CanAccessAsync(_outsider, channel.Id, CancellationToken.None));
        Assert.Contains((await service.GetAllAsync(_outsider, CancellationToken.None)), room => room.Id == channel.Id);
    }


    [Fact]
    public async Task Owner_CanInviteContactDirectly()
    {
        var service = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);

        var (created, _) = await service.CreatePrivateRoomAsync(_owner, "Invite Bunker", "Test");

        await service.AddMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        Assert.True(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));
        Assert.Contains(
            await service.GetAllAsync(_invited, CancellationToken.None),
            room => room.Id == created.Id);

        // Inviting again is idempotent, but non-owners cannot invite.
        await service.AddMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        await Assert.ThrowsAsync<ChatException>(() =>
            service.AddMemberAsync(_invited, created.Id, _outsider, CancellationToken.None));
        Assert.False(await service.CanAccessAsync(_outsider, created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Members_CanBeRemoved_AndCodeCanBeRotated()
    {
        var service = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);

        var (created, code) = await service.CreatePrivateRoomAsync(_owner, "Rotating Bunker", "Test");
        await service.JoinPrivateRoomAsync(_invited, code);

        var members = await service.GetMembersAsync(_owner, created.Id, CancellationToken.None);
        Assert.Equal(2, members.Count);
        Assert.Contains(members, member => member.UserId == _owner && member.IsOwner);
        Assert.Contains(members, member => member.UserId == _invited && !member.IsOwner);

        // The member who joined with the old code is named in the new list.
        var newCode = await service.RotateCodeAsync(_owner, created.Id, 2, [_owner, _invited]);
        Assert.NotEqual(code, newCode);
        await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_outsider, code));
        await service.JoinPrivateRoomAsync(_outsider, newCode);

        await service.RemoveMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        Assert.False(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));
        await Assert.ThrowsAsync<ChatException>(() =>
            service.RemoveMemberAsync(_owner, created.Id, _owner, CancellationToken.None));
    }

    [Fact]
    public async Task A_Member_The_Owner_Removed_Cannot_Rejoin_With_A_Code()
    {
        var service = CreateChannelService();
        var (created, code) = await service.CreatePrivateRoomAsync(_owner, "Closed Circle", "Test");
        await service.JoinPrivateRoomAsync(_invited, code);

        await service.RemoveMemberAsync(_owner, created.Id, _invited, CancellationToken.None);

        // Neither the old code nor a new one shared where they can read it.
        var removed = await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_invited, code));
        Assert.Equal("room_removed", removed.Code);
        var newCode = await service.RotateCodeAsync(_owner, created.Id, 2, [_owner]);
        await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_invited, newCode));
        Assert.False(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));

        // Only the owner can bring them back, which lifts the removal.
        await service.AddMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        Assert.True(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));
        await service.RemoveMemberAsync(_invited, created.Id, _invited, CancellationToken.None);
        await service.JoinPrivateRoomAsync(_invited, newCode);
        Assert.True(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Leaving_On_Your_Own_Does_Not_Lock_You_Out()
    {
        var service = CreateChannelService();
        var (created, code) = await service.CreatePrivateRoomAsync(_owner, "Open Door", "Test");
        await service.JoinPrivateRoomAsync(_invited, code);

        await service.RemoveMemberAsync(_invited, created.Id, _invited, CancellationToken.None);
        await service.JoinPrivateRoomAsync(_invited, code);

        Assert.True(await service.CanAccessAsync(_invited, created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Leaving_Before_The_Owner_Removes_You_Does_Not_Dodge_The_Removal()
    {
        var service = CreateChannelService();
        var (created, code) = await service.CreatePrivateRoomAsync(_owner, "No Dodging", "Test");
        await service.JoinPrivateRoomAsync(_invited, code);
        await service.RemoveMemberAsync(_invited, created.Id, _invited, CancellationToken.None);

        await service.RemoveMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        // Removing a user id that does not exist is a no-op, not an error.
        await service.RemoveMemberAsync(_owner, created.Id, Guid.NewGuid(), CancellationToken.None);

        await Assert.ThrowsAsync<ChatException>(() =>
            service.JoinPrivateRoomAsync(_invited, code));
    }

    [Fact]
    public async Task Messages_Sent_After_An_Invite_Are_Unread_For_The_Invited_Member()
    {
        var service = CreateChannelService();
        var chats = CreateChatService();
        var (created, _) = await service.CreatePrivateRoomAsync(_owner, "Offline Invite", "Test");
        await chats.SendAsync(_owner, created.Id, string.Empty, "before-invite", null, TestEnvelopes.For(_owner), CancellationToken.None);

        // The owner invites while the contact is offline and keeps writing.
        await service.AddMemberAsync(_owner, created.Id, _invited, CancellationToken.None);
        await chats.SendAsync(_owner, created.Id, string.Empty, "after-invite-1", null, TestEnvelopes.For(_owner), CancellationToken.None);
        var newest = await chats.SendAsync(_owner, created.Id, string.Empty, "after-invite-2", null, TestEnvelopes.For(_owner), CancellationToken.None);

        var listed = (await service.GetAllAsync(_invited, CancellationToken.None))
            .Single(room => room.Id == created.Id);
        Assert.Equal(2, listed.UnreadCount);
        // How far "mark as read" has to reach, for a client that never
        // opened the room.
        Assert.Equal(newest.Message.SentAt, listed.NewestUnreadAt);
        // The owner wrote them all: nothing unread, and no time for it.
        var own = (await service.GetAllAsync(_owner, CancellationToken.None))
            .Single(room => room.Id == created.Id);
        Assert.Equal(0, own.UnreadCount);
        Assert.Null(own.NewestUnreadAt);

        // Stable across reloads until the room is actually opened.
        var again = (await service.GetAllAsync(_invited, CancellationToken.None))
            .Single(room => room.Id == created.Id);
        Assert.Equal(2, again.UnreadCount);
    }

    [Fact]
    public async Task Messages_In_A_Room_Created_While_Offline_Are_Unread()
    {
        var service = CreateChannelService();
        var chats = CreateChatService();
        var channel = await service.CreateAsync(new CreateChannelRequest("Raid", "Neu"), CancellationToken.None);
        await chats.SendAsync(_owner, channel.Id, "Heute 20 Uhr", "new-room", CancellationToken.None);

        var listed = (await service.GetAllAsync(_outsider, CancellationToken.None))
            .Single(room => room.Id == channel.Id);
        Assert.Equal(1, listed.UnreadCount);
    }

    [Fact]
    public async Task A_New_Account_Does_Not_See_Existing_History_As_Unread()
    {
        var service = CreateChannelService();
        var chats = CreateChatService();
        var channel = await service.CreateAsync(new CreateChannelRequest("Archiv", "Alt"), CancellationToken.None);
        await chats.SendAsync(_owner, channel.Id, "Alte Nachricht", "old-history", CancellationToken.None);

        var newcomer = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.Add(User(newcomer, "newcomer"));
            await db.SaveChangesAsync();
        }

        var listed = (await service.GetAllAsync(newcomer, CancellationToken.None))
            .Single(room => room.Id == channel.Id);
        Assert.Equal(0, listed.UnreadCount);

        // Anything written after the account exists does count.
        await chats.SendAsync(_owner, channel.Id, "Neue Nachricht", "new-history", CancellationToken.None);
        var refreshed = (await service.GetAllAsync(newcomer, CancellationToken.None))
            .Single(room => room.Id == channel.Id);
        Assert.Equal(1, refreshed.UnreadCount);
    }

    private ChannelService CreateChannelService() => new(
        _factory,
        new PresenceService(),
        TimeProvider.System,
        NullLogger<ChannelService>.Instance);

    private ChatService CreateChatService() => new(
        _factory,
        TimeProvider.System,
        NullLogger<ChatService>.Instance);

    /// <summary>With the account identity <see cref="TestRooms"/> signs rooms' lists with.</summary>
    private static User User(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = char.ToUpperInvariant(username[0]) + username[1..],
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow,
        IdentityPublicKey = TestDevices.IdentityOf(id).PublicKey
    };

    public void Dispose() => _factory.Dispose();
}
