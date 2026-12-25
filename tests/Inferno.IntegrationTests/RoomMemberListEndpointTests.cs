using System.Net;
using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Private rooms over HTTP: a room exists only with its owner's signed list,
/// joining takes a proof of the code for the joiner's own account, members
/// read the list with the proofs, and only the owner stores a newer list
/// (with the same invitations) or replaces the code.
/// </summary>
public sealed class RoomMemberListEndpointTests
{
    [Fact]
    public async Task Members_read_the_owners_list_with_the_proofs_and_only_the_owner_stores_newer_ones()
    {
        await using var factory = new InfernoServerFactory();
        var owner = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(owner.AccessToken, "member");
        var outsider = await factory.RegisterInvitedUserAsync(owner.AccessToken, "outsider");
        using var ownerClient = factory.CreateClientWithToken(owner.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var outsiderClient = factory.CreateClientWithToken(outsider.AccessToken);

        var (room, code) = await TestRooms.CreateAsync(ownerClient, owner, "bunker", "geheim");
        await TestRooms.JoinAsync(memberClient, member.User.Id, code);
        var path = $"/api/e2ee/channels/{room.Id}/member-list";
        var identity = TestDevices.IdentityOf(owner.User.Id);
        var ticket = TestRooms.TicketOf(code);

        // Members read it as signed, with the proof that counts the member in.
        var read = await memberClient.GetFromJsonAsync<RoomMembershipDto>(path);
        Assert.NotNull(read);
        Assert.Equal(1, read.List.Version);
        Assert.Equal([owner.User.Id], read.List.MemberIds);
        Assert.Equal([ticket], read.List.Tickets);
        Assert.True(RoomMemberListCrypto.Verify(identity.PublicKey, room.Id, owner.User.Id, read.List));
        Assert.Equal(member.User.Id, Assert.Single(read.Joins).UserId);
        Assert.Equal(
            new HashSet<Guid> { owner.User.Id, member.User.Id },
            RoomMemberListCrypto.EffectiveMembers(read.List, read.Joins).ToHashSet());

        // Somebody outside the room learns nothing about it.
        using (var outside = await outsiderClient.GetAsync(path))
        {
            Assert.False(outside.IsSuccessStatusCode);
            Assert.Equal("forbidden", await TestHttp.ReadErrorCodeAsync(outside));
        }

        // A member cannot sign the room's list, not even with its own identity.
        await TestRooms.EnsureIdentityAsync(memberClient, member);
        var byMember = TestRooms.Sign(member.User.Id, room.Id, 5, [member.User.Id, outsider.User.Id], [ticket]);
        using (var refused = await memberClient.PutAsJsonAsync(path, byMember))
        {
            Assert.Equal("forbidden", await TestHttp.ReadErrorCodeAsync(refused));
        }

        // A list changed after signing; one with other invitations.
        var second = TestRooms.Sign(owner.User.Id, room.Id, 2, [owner.User.Id], [ticket], [member.User.Id]);
        using (var tampered = await ownerClient.PutAsJsonAsync(path, second with { MemberIds = [owner.User.Id, outsider.User.Id] }))
        {
            Assert.Equal("member_list_invalid", await TestHttp.ReadErrorCodeAsync(tampered));
        }

        var otherTicket = TestRooms.TicketOf(RoomInviteCrypto.NewCode());
        foreach (var tickets in new[] { Array.Empty<string>(), [otherTicket], [ticket, otherTicket] })
        {
            using var changed = await ownerClient.PutAsJsonAsync(path, TestRooms.Sign(owner.User.Id, room.Id, 2, [owner.User.Id], tickets));
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
            Assert.Equal("member_list_invalid", await TestHttp.ReadErrorCodeAsync(changed));
        }

        // The owner removes the member: the list excludes them.
        using (var stored = await ownerClient.PutAsJsonAsync(path, second))
        {
            Assert.Equal(HttpStatusCode.NoContent, stored.StatusCode);
        }

        // The same version again, or a lower one.
        foreach (var version in new long[] { 2, 1 })
        {
            using var outdated = await ownerClient.PutAsJsonAsync(path, TestRooms.Sign(owner.User.Id, room.Id, version, [owner.User.Id, outsider.User.Id], [ticket]));
            Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
            Assert.Equal("member_list_outdated", await TestHttp.ReadErrorCodeAsync(outdated));
        }

        var latest = await ownerClient.GetFromJsonAsync<RoomMembershipDto>(path);
        Assert.Equal(2, latest!.List.Version);
        Assert.Equal([member.User.Id], latest.List.Excluded);
        Assert.DoesNotContain(member.User.Id, RoomMemberListCrypto.EffectiveMembers(latest.List, latest.Joins));
    }

    [Fact]
    public async Task A_room_is_created_only_with_its_owners_first_list()
    {
        await using var factory = new InfernoServerFactory();
        var owner = await factory.RegisterFirstAdminAsync();
        var other = await factory.RegisterInvitedUserAsync(owner.AccessToken, "other");
        using var ownerClient = factory.CreateClientWithToken(owner.AccessToken);
        using var otherClient = factory.CreateClientWithToken(other.AccessToken);
        await TestRooms.EnsureIdentityAsync(ownerClient, owner);

        async Task<string> RefusedAsync(HttpClient client, PrivateRoomCreateRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/channels/private", request);
            Assert.False(response.IsSuccessStatusCode);
            return await TestHttp.ReadErrorCodeAsync(response);
        }

        var (request, _) = TestRooms.Create(owner.User.Id, "bunker");
        var ticket = Assert.Single(request.MemberList.Tickets);

        // Without a list, with one of another identity, for another room, or
        // naming somebody besides the owner.
        Assert.Equal("member_list_invalid", await RefusedAsync(ownerClient, request with { MemberList = null! }));
        Assert.Equal("member_list_invalid", await RefusedAsync(ownerClient, request with
        {
            MemberList = RoomMemberListCrypto.Sign(
                AccountIdentityCrypto.Generate().PrivateKey, request.ChannelId, owner.User.Id, 1, DateTimeOffset.UtcNow, [owner.User.Id], [ticket], [])
        }));
        Assert.Equal("member_list_invalid", await RefusedAsync(ownerClient, request with { ChannelId = Guid.NewGuid() }));
        Assert.Equal("member_list_invalid", await RefusedAsync(ownerClient, request with
        {
            MemberList = TestRooms.Sign(owner.User.Id, request.ChannelId, 1, [owner.User.Id, other.User.Id], [ticket])
        }));

        // An account without an identity cannot sign the first list.
        Assert.Equal("identity_missing", await RefusedAsync(otherClient, TestRooms.Create(other.User.Id, "mine").Request));

        using var created = await ownerClient.PostAsJsonAsync("/api/channels/private", request);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(request.ChannelId, (await InfernoServerFactory.ReadJsonAsync<ChannelDto>(created)).Id);
    }

    [Fact]
    public async Task Joining_takes_a_proof_of_the_code_for_ones_own_account()
    {
        await using var factory = new InfernoServerFactory();
        var owner = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(owner.AccessToken, "member");
        var outsider = await factory.RegisterInvitedUserAsync(owner.AccessToken, "outsider");
        using var ownerClient = factory.CreateClientWithToken(owner.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var outsiderClient = factory.CreateClientWithToken(outsider.AccessToken);
        var (room, code) = await TestRooms.CreateAsync(ownerClient, owner, "bunker");

        async Task<string> RefusedAsync(JoinPrivateRoomRequest request)
        {
            using var response = await outsiderClient.PostAsJsonAsync("/api/channels/private/join", request);
            Assert.False(response.IsSuccessStatusCode);
            return await TestHttp.ReadErrorCodeAsync(response);
        }

        var lookup = TestRooms.LookupOf(code);
        var otherSecret = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;

        // A code of no room; a wrong proof; somebody else's proof.
        Assert.Equal("room_code_invalid", await RefusedAsync(TestRooms.Join(outsider.User.Id, RoomInviteCrypto.NewCode())));
        Assert.Equal("room_proof_invalid", await RefusedAsync(new JoinPrivateRoomRequest(lookup, RoomInviteCrypto.ProveJoin(otherSecret, outsider.User.Id))));
        Assert.Equal("room_proof_invalid", await RefusedAsync(TestRooms.Join(member.User.Id, code)));
        Assert.Equal("room_proof_invalid", await RefusedAsync(new JoinPrivateRoomRequest(lookup, "not a proof")));
        using (var outside = await outsiderClient.GetAsync($"/api/e2ee/channels/{room.Id}/member-list"))
        {
            Assert.Equal("forbidden", await TestHttp.ReadErrorCodeAsync(outside));
        }

        // A member the owner removed knows the code, but is not let back in.
        await TestRooms.JoinAsync(memberClient, member.User.Id, code);
        using (var removed = await ownerClient.DeleteAsync($"/api/channels/{room.Id}/members/{member.User.Id}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        using var rejoin = await memberClient.PostAsJsonAsync("/api/channels/private/join", TestRooms.Join(member.User.Id, code));
        Assert.Equal(HttpStatusCode.Forbidden, rejoin.StatusCode);
        Assert.Equal("room_removed", await TestHttp.ReadErrorCodeAsync(rejoin));
    }

    [Fact]
    public async Task Only_the_owner_replaces_the_code()
    {
        await using var factory = new InfernoServerFactory();
        var owner = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(owner.AccessToken, "member");
        using var ownerClient = factory.CreateClientWithToken(owner.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        var (room, code) = await TestRooms.CreateAsync(ownerClient, owner, "bunker");
        await TestRooms.JoinAsync(memberClient, member.User.Id, code);
        var path = $"/api/channels/{room.Id}/rotate-code";

        RotateRoomCodeRequest Rotation(Guid signer, long version, string newCode) => new(
            TestRooms.LookupOf(newCode),
            TestRooms.Sign(signer, room.Id, version, [owner.User.Id, member.User.Id], [TestRooms.TicketOf(newCode)]));

        // A member, with a list of their own.
        await TestRooms.EnsureIdentityAsync(memberClient, member);
        using (var byMember = await memberClient.PostAsJsonAsync(path, Rotation(member.User.Id, 2, RoomInviteCrypto.NewCode())))
        {
            Assert.Equal("forbidden", await TestHttp.ReadErrorCodeAsync(byMember));
        }

        // The owner, with a list that is not newer.
        using (var outdated = await ownerClient.PostAsJsonAsync(path, Rotation(owner.User.Id, 1, RoomInviteCrypto.NewCode())))
        {
            Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
            Assert.Equal("member_list_outdated", await TestHttp.ReadErrorCodeAsync(outdated));
        }

        var newCode = RoomInviteCrypto.NewCode();
        using (var rotated = await ownerClient.PostAsJsonAsync(path, Rotation(owner.User.Id, 2, newCode)))
        {
            Assert.Equal(HttpStatusCode.NoContent, rotated.StatusCode);
        }

        // The old code finds no room; the member stays, named in the list.
        var outsider = await factory.RegisterInvitedUserAsync(owner.AccessToken, "outsider");
        using var outsiderClient = factory.CreateClientWithToken(outsider.AccessToken);
        using (var old = await outsiderClient.PostAsJsonAsync("/api/channels/private/join", TestRooms.Join(outsider.User.Id, code)))
        {
            Assert.Equal("room_code_invalid", await TestHttp.ReadErrorCodeAsync(old));
        }

        var membership = await memberClient.GetFromJsonAsync<RoomMembershipDto>($"/api/e2ee/channels/{room.Id}/member-list");
        Assert.Contains(member.User.Id, membership!.List.MemberIds);
        Assert.Empty(membership.Joins);
        await TestRooms.JoinAsync(outsiderClient, outsider.User.Id, newCode);
    }
}
