using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Private rooms between real client devices and the real server: whoever
/// joins with the code reads along at once, without the owner's app; whom
/// the server adds on its own gets nothing, also with a removed member's
/// valid proof.
/// </summary>
public sealed class PrivateRoomCodeTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_room_the_server_lists_as_public_later_stays_private_on_a_device_that_knows_it()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        Assert.False(bert.E2ee.RemembersPrivateRoom(room.Id));

        // Checking the list (as sending does) is what makes it known here.
        await bert.E2ee.EncryptRoomMessageAsync(room.Id, "Hallo", Guid.NewGuid().ToString("N"));
        Assert.True(bert.E2ee.RemembersPrivateRoom(room.Id));

        // The server turns the room public: this device keeps it private,
        // and without the room's list nothing goes out.
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.Channels
                .Where(channel => channel.Id == room.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(channel => channel.IsPrivate, false));
        }

        var listed = Assert.Single(await bert.Api.GetChannelsAsync(), channel => channel.Id == room.Id);
        Assert.False(listed.IsPrivate);
        Assert.True(Inferno.Client.ViewModels.ShellViewModel.StaysPrivate(listed, bert.E2ee.RemembersPrivateRoom(room.Id)).IsPrivate);

        // Once the short send cache is gone, the room's list is asked for
        // again and the "public" room has none: nothing is encrypted for it.
        bert.E2ee.ForgetSendKeys();
        await Assert.ThrowsAnyAsync<Exception>(() => bert.E2ee.EncryptRoomMessageAsync(room.Id, "Noch da?", Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task Who_joins_with_the_code_reads_along_while_the_owners_app_is_closed()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        Guid roomId;
        string code;
        using (var anna = await ClientDevice.SignInAsync(_factory, "anna"))
        {
            (var room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
            roomId = room.Id;
        }

        // Anna's app is closed from here on: nobody confirms anybody.
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        await carl.E2ee.JoinPrivateRoomAsync(code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal));
        var leftOut = new List<string>();
        carl.E2ee.RoomMembersNotAdmitted += (_, names) => leftOut.AddRange(names);

        var sent = await SendAsync(carl, roomId, "Bert, liest du mit?");

        Assert.Empty(leftOut);
        Assert.Equal("Bert, liest du mit?", (await ReadAsync(bert, roomId, sent))?.Text);
    }

    [Fact]
    public async Task A_member_the_server_adds_without_the_code_gets_nothing_until_the_owner_admits_them()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "dora");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var dora = await ClientDevice.SignInAsync(_factory, "dora");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        // The server puts Dora into the room, without the code.
        await WithDatabaseAsync(db =>
        {
            db.ChannelMembers.Add(new ChannelMember { ChannelId = room.Id, UserId = dora.UserId, JoinedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });

        var leftOut = new List<string>();
        bert.E2ee.RoomMembersNotAdmitted += (channelId, names) =>
        {
            Assert.Equal(room.Id, channelId);
            leftOut.AddRange(names);
        };
        var sent = await SendAsync(bert, room.Id, "nicht für Dora");

        Assert.Equal(["dora"], leftOut);
        Assert.Null(await ReadAsync(dora, room.Id, sent));
        Assert.Equal("nicht für Dora", (await ReadAsync(anna, room.Id, sent))?.Text);

        // Dora's own app tells her the others do not write to her.
        var doraWarned = false;
        dora.E2ee.SelfNotAdmittedInRoom += channelId => doraWarned = channelId == room.Id;
        await dora.E2ee.EncryptRoomMessageAsync(room.Id, "hallo?", ClientNonce.Create());
        Assert.True(doraWarned);

        // The owner sees whom the server added and takes her in.
        var admission = await anna.E2ee.GetRoomAdmissionAsync(room.Id);
        Assert.True(admission.Applies);
        Assert.Equal([dora.UserId], admission.NotAdmitted.Select(member => member.UserId));
        await anna.E2ee.ConfirmRoomMembersAsync(room.Id, [dora.UserId], []);
        Assert.Empty((await anna.E2ee.GetRoomAdmissionAsync(room.Id)).NotAdmitted);

        bert.E2ee.ForgetSendKeys(room.Id);
        var admitted = await SendAsync(bert, room.Id, "jetzt auch für Dora");
        Assert.Equal("jetzt auch für Dora", (await ReadAsync(dora, room.Id, admitted))?.Text);
    }

    [Fact]
    public async Task A_removed_member_who_knows_the_code_stays_out_even_if_the_server_lets_him_back()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        await carl.E2ee.JoinPrivateRoomAsync(code);

        // Removed as the room's management does it: the list first, then the
        // server.
        await anna.E2ee.RemoveFromRoomMemberListAsync(room.Id, carl.UserId);
        await anna.Api.RemoveChannelMemberAsync(room.Id, carl.UserId);

        // Carl still knows the code; the server does not let him in.
        var refused = await Assert.ThrowsAsync<ApiException>(() => carl.E2ee.JoinPrivateRoomAsync(code));
        Assert.Equal("room_removed", refused.Code);

        // The server lets him back anyway, with a fresh and valid proof.
        var secret = RoomInviteCrypto.Parse(code)!;
        await WithDatabaseAsync(async db =>
        {
            await db.ChannelRemovals.Where(removal => removal.ChannelId == room.Id).ExecuteDeleteAsync();
            db.ChannelMembers.Add(new ChannelMember
            {
                ChannelId = room.Id,
                UserId = carl.UserId,
                JoinedAt = DateTimeOffset.UtcNow,
                JoinTicket = RoomInviteCrypto.Ticket(secret),
                JoinProof = RoomInviteCrypto.ProveJoin(secret, carl.UserId)
            });
            await db.SaveChangesAsync();
        });

        var leftOut = new List<string>();
        bert.E2ee.RoomMembersNotAdmitted += (_, names) => leftOut.AddRange(names);
        var sent = await SendAsync(bert, room.Id, "ohne Carl");

        Assert.Equal(["carl"], leftOut);
        Assert.Null(await ReadAsync(carl, room.Id, sent));
        Assert.Equal("ohne Carl", (await ReadAsync(anna, room.Id, sent))?.Text);
    }

    [Fact]
    public async Task A_new_code_keeps_everyone_and_the_old_one_opens_nothing()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "dora");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");
        using var dora = await ClientDevice.SignInAsync(_factory, "dora");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        // Carl, added by Anna, is named; Bert is a member by his proof.
        await anna.Api.AddChannelMemberAsync(room.Id, carl.UserId);
        await anna.E2ee.AddToRoomMemberListAsync(room.Id, carl.UserId);

        var newCode = await anna.E2ee.RotateRoomCodeAsync(room.Id);

        Assert.NotEqual(code, newCode);
        var old = await Assert.ThrowsAsync<ApiException>(() => dora.E2ee.JoinPrivateRoomAsync(code));
        Assert.Equal("room_code_invalid", old.Code);

        // The list names both now, and the proofs went with the old code.
        var membership = await bert.Api.GetRoomMembershipAsync(room.Id);
        Assert.NotNull(membership);
        Assert.Empty(membership.Joins);
        Assert.Equal(new HashSet<Guid> { anna.UserId, bert.UserId, carl.UserId }, membership.List.MemberIds.ToHashSet());
        Assert.Equal([TestRooms.TicketOf(newCode)], membership.List.Tickets);

        var sent = await SendAsync(anna, room.Id, "neuer Code, alle noch da");
        Assert.Equal("neuer Code, alle noch da", (await ReadAsync(bert, room.Id, sent))?.Text);
        Assert.Equal("neuer Code, alle noch da", (await ReadAsync(carl, room.Id, sent))?.Text);

        // The new code works at once.
        await dora.E2ee.JoinPrivateRoomAsync(newCode);
        bert.E2ee.ForgetSendKeys(room.Id);
        var welcome = await SendAsync(bert, room.Id, "willkommen");
        Assert.Equal("willkommen", (await ReadAsync(dora, room.Id, welcome))?.Text);
    }

    [Fact]
    public async Task Who_joins_while_the_code_is_replaced_keeps_their_place()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        Func<Task>? beforeRotate = null;
        using var anna = await ClientDevice.SignInAsync(
            _factory,
            "anna",
            between: inner => new BeforeRequestHandler(inner, request =>
                request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/rotate-code", StringComparison.Ordinal)
                    ? Interlocked.Exchange(ref beforeRotate, null)
                    : null));
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");

        // Bert joins after Anna's app read the room, before her new list arrives.
        beforeRotate = async () => await bert.E2ee.JoinPrivateRoomAsync(code);
        await anna.E2ee.RotateRoomCodeAsync(room.Id);

        Assert.Null(beforeRotate);
        var membership = await anna.Api.GetRoomMembershipAsync(room.Id);
        Assert.Contains(bert.UserId, membership!.List.MemberIds);
        var sent = await SendAsync(anna, room.Id, "du bist dabei");
        Assert.Equal("du bist dabei", (await ReadAsync(bert, room.Id, sent))?.Text);
    }

    private static async Task<MessageDto> SendAsync(ClientDevice device, Guid roomId, string text)
    {
        var nonce = ClientNonce.Create();
        var envelope = await device.E2ee.EncryptRoomMessageAsync(roomId, text, nonce);
        return await device.Api.SendChannelMessageAsync(roomId, new QuickReplyRequest(string.Empty, nonce, envelope));
    }

    private static Task<E2eeWhisperPayload?> ReadAsync(ClientDevice reader, Guid roomId, MessageDto message) =>
        reader.E2ee.TryDecryptRoomMessageAsync(
            roomId,
            message.AuthorId,
            message.EncryptedContent!,
            message.ClientNonce,
            message.SentAt,
            null);

    private async Task WithDatabaseAsync(Func<InfernoDbContext, Task> change)
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        await change(db);
    }

    /// <summary>Runs what <paramref name="before"/> picks for a request before the request goes on.</summary>
    private sealed class BeforeRequestHandler(HttpMessageHandler inner, Func<HttpRequestMessage, Func<Task>?> before)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (before(request) is { } action)
            {
                await action();
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
