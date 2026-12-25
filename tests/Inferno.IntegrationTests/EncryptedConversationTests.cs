using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The rule between real client devices and the real server: whispers and
/// private rooms carry ciphertext only, public rooms carry plaintext.
/// </summary>
public sealed class EncryptedConversationTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_Whisper_Carries_Ciphertext_Only()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);

        // What a modified client would send.
        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            anna.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest("lesbar", ClientNonce.Create())));
        Assert.Equal("encryption_required", refused.Code);

        var nonce = ClientNonce.Create();
        var envelope = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "nur für Bert", nonce);
        var sent = await anna.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
        Assert.Equal(envelope, sent.EncryptedContent);

        // Bert reads what the server hands him, not what Anna was answered.
        var stored = Assert.Single((await bert.Api.GetWhisperMessagesAsync(whisper.Id)).Messages);
        var read = await bert.E2ee.TryDecryptWhisperAsync(
            whisper.Id,
            stored.AuthorId,
            stored.EncryptedContent,
            stored.ClientNonce,
            stored.SentAt);
        Assert.Equal("nur für Bert", read?.Text);
    }

    [Fact]
    public async Task A_Private_Room_Is_Encrypted_For_Members_With_A_Device_And_Names_The_Others()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var carl = await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        // Carl joined with the code, but has never opened Inferno on a device.
        using var carlHttp = _factory.CreateClientWithToken(carl.AccessToken);
        await TestRooms.JoinAsync(carlHttp, carl.User.Id, code);

        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            anna.Api.SendChannelMessageAsync(room.Id, new QuickReplyRequest("lesbar", ClientNonce.Create())));
        Assert.Equal("encryption_required", refused.Code);

        var leftOut = new List<string>();
        anna.E2ee.RoomMembersWithoutDevice += (channelId, names) =>
        {
            Assert.Equal(room.Id, channelId);
            leftOut.AddRange(names);
        };
        var nonce = ClientNonce.Create();
        var envelope = await anna.E2ee.EncryptRoomMessageAsync(room.Id, "nur für den Bunker", nonce);

        // The room is not held up by the member who cannot read: he is named.
        var members = await anna.Api.GetChannelMembersAsync(room.Id);
        Assert.Equal([members.Single(member => member.UserId == carl.User.Id).DisplayName], leftOut);

        await anna.Api.SendChannelMessageAsync(room.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
        var stored = Assert.Single((await bert.Api.GetMessagesAsync(room.Id)).Messages);
        Assert.Equal(string.Empty, stored.Content);
        var read = await bert.E2ee.TryDecryptRoomMessageAsync(
            room.Id,
            stored.AuthorId,
            stored.EncryptedContent!,
            stored.ClientNonce,
            stored.SentAt,
            null);
        Assert.Equal("nur für den Bunker", read?.Text);
    }

    [Fact]
    public async Task A_Member_Who_Joins_A_Private_Room_Later_Gets_The_History_From_The_Join_On()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Raid Night", "Nur wir");

        var early = ClientNonce.Create();
        var first = await anna.Api.SendChannelMessageAsync(room.Id, new QuickReplyRequest(
            string.Empty, early, await anna.E2ee.EncryptRoomMessageAsync(room.Id, "vor Bert", early)));
        await bert.E2ee.JoinPrivateRoomAsync(code);
        // Nothing yet for Bert to show in his chat list.
        Assert.Null((await bert.Api.GetChannelsAsync()).Single(channel => channel.Id == room.Id).LastMessage);
        // What Anna's app does on the realtime event that the room's members changed.
        anna.E2ee.ForgetSendKeys(room.Id);
        var late = ClientNonce.Create();
        await anna.Api.SendChannelMessageAsync(room.Id, new QuickReplyRequest(
            string.Empty, late, await anna.E2ee.EncryptRoomMessageAsync(room.Id, "mit Bert", late)));

        // What was written before Bert joined stays under a sender key he never
        // got. The server does not hand it to him: not the envelope, not who
        // wrote when.
        var page = await bert.Api.GetMessagesAsync(room.Id);
        var stored = Assert.Single(page.Messages);
        Assert.False(page.HasMore);
        var read = await bert.E2ee.TryDecryptRoomMessageAsync(
            room.Id,
            stored.AuthorId,
            stored.EncryptedContent!,
            stored.ClientNonce,
            stored.SentAt,
            null);
        Assert.Equal("mit Bert", read?.Text);

        // Also not when reading on from a cursor before the join.
        var newer = await bert.Api.GetMessagesAfterAsync(room.Id, first.SentAt.AddSeconds(-1), Guid.Empty);
        Assert.Equal([stored.Id], newer.Messages.Select(message => message.Id));

        // Anna, there from the start, keeps both.
        Assert.Equal(2, (await anna.Api.GetMessagesAsync(room.Id)).Messages.Count);

        // The room list tells each app where its history starts, and brings
        // the newest message each may see, for the preview.
        var bertsRoom = (await bert.Api.GetChannelsAsync()).Single(channel => channel.Id == room.Id);
        Assert.Equal(stored.Id, bertsRoom.LastMessage?.Id);
        Assert.Equal(stored.EncryptedContent, bertsRoom.LastMessage?.EncryptedContent);
        Assert.NotNull(bertsRoom.MemberSince);
        Assert.True(bertsRoom.MemberSince > first.SentAt);
        var annasRoom = (await anna.Api.GetChannelsAsync()).Single(channel => channel.Id == room.Id);
        Assert.NotNull(annasRoom.MemberSince);
        Assert.True(annasRoom.MemberSince <= first.SentAt);
        Assert.All(
            (await bert.Api.GetChannelsAsync()).Where(channel => !channel.IsPrivate),
            channel => Assert.Null(channel.MemberSince));
    }

    [Fact]
    public async Task A_Public_Room_Carries_Plaintext_And_Takes_No_Envelope()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var lobby = (await anna.Api.GetChannelsAsync()).First(channel => !channel.IsPrivate);

        var sent = await anna.Api.SendChannelMessageAsync(lobby.Id, new QuickReplyRequest("für alle", ClientNonce.Create()));
        Assert.Equal("für alle", sent.Content);

        // The room list brings it along, for the preview in the chat list.
        var listed = (await anna.Api.GetChannelsAsync()).Single(channel => channel.Id == lobby.Id);
        Assert.Equal(sent.Id, listed.LastMessage?.Id);
        Assert.Equal("für alle", listed.LastMessage?.Content);

        // Public rooms are never encrypted: an envelope there is refused.
        var refused = await Assert.ThrowsAsync<ApiException>(() => anna.Api.SendChannelMessageAsync(
            lobby.Id,
            new QuickReplyRequest(string.Empty, ClientNonce.Create(), TestEnvelopes.For(admin.User.Id))));
        Assert.Equal("e2ee_public_room_unsupported", refused.Code);
    }
}
