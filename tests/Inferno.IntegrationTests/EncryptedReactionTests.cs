using Microsoft.AspNetCore.SignalR;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Reactions in encrypted conversations between real clients and the real
/// server: an envelope per member and message, opened and counted on the
/// devices; the server learns who reacted, not with what.
/// </summary>
public sealed class EncryptedReactionTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_reaction_in_a_whisper_is_sealed_and_counted_on_the_devices()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var nonce = ClientNonce.Create();
        var sent = await anna.Api.SendWhisperMessageAsync(
            whisper.Id,
            new QuickReplyRequest(string.Empty, nonce, await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Pizza?", nonce)));

        await using var annaHub = new HubParticipant(_factory, anna.Session.AccessToken!);
        await using var bertHub = new HubParticipant(_factory, bert.Session.AccessToken!);
        var arrived = annaHub.Expect<EncryptedReactionUpdateDto>(RealtimeNames.ClientEvents.EncryptedReactionUpdated);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        // The emoji in plain text is refused.
        var plain = await Assert.ThrowsAsync<HubException>(() =>
            bertHub.SendAsync(RealtimeNames.HubMethods.ToggleReaction, sent.Id, true, "🔥"));
        Assert.Contains("encryption_required", plain.Message);

        var envelope = await bert.E2ee.EncryptWhisperReactionAsync(whisper.Id, anna.UserId, nonce, "🔥");
        Assert.DoesNotContain("🔥", envelope, StringComparison.Ordinal);
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, sent.Id, true, envelope);

        var update = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((sent.Id, true, whisper.Id, bert.UserId, envelope), (update.MessageId, update.IsWhisper, update.ConversationId, update.UserId, update.EncryptedContent));
        var opened = await anna.E2ee.TryDecryptWhisperReactionAsync(whisper.Id, bert.UserId, envelope, update.UpdatedAt, sent.ClientNonce);
        Assert.Equal("🔥", opened?.Emoji);

        // The history carries the envelope, not a count.
        var stored = Assert.Single((await anna.Api.GetWhisperMessagesAsync(whisper.Id)).Messages);
        Assert.Empty(stored.Reactions ?? []);
        Assert.Equal(envelope, Assert.Single(stored.EncryptedReactions!).EncryptedContent);
    }

    [Fact]
    public async Task A_reaction_moved_to_another_message_is_not_counted()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var question = ClientNonce.Create();
        var other = ClientNonce.Create();
        var envelope = await bert.E2ee.EncryptWhisperReactionAsync(whisper.Id, anna.UserId, question, "👍");

        // Hung on another message by the server: the nonce gives it away.
        Assert.Null(await anna.E2ee.TryDecryptWhisperReactionAsync(whisper.Id, bert.UserId, envelope, DateTimeOffset.UtcNow, other));
        Assert.Equal("👍", (await anna.E2ee.TryDecryptWhisperReactionAsync(whisper.Id, bert.UserId, envelope, DateTimeOffset.UtcNow, question))?.Emoji);

        // A message envelope is no reaction, and a reaction no message.
        var message = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "👍", question);
        Assert.Null(await bert.E2ee.TryDecryptWhisperReactionAsync(whisper.Id, anna.UserId, message, DateTimeOffset.UtcNow, question));
        var asMessage = await anna.E2ee.TryDecryptWhisperAsync(whisper.Id, bert.UserId, envelope, question, DateTimeOffset.UtcNow);
        Assert.False(asMessage?.IsMessage ?? false);
    }

    [Fact]
    public async Task A_private_room_takes_sealed_reactions_and_a_public_room_plain_ones()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        var channelId = room.Id;
        var nonce = ClientNonce.Create();
        var sent = await anna.Api.SendChannelMessageAsync(
            channelId,
            new QuickReplyRequest(string.Empty, nonce, await anna.E2ee.EncryptRoomMessageAsync(channelId, "Treffen?", nonce)));
        var lobby = (await anna.Api.GetChannelsAsync()).First(channel => !channel.IsPrivate);
        var open = await anna.Api.SendChannelMessageAsync(lobby.Id, new QuickReplyRequest("offen", ClientNonce.Create()));

        await using var bertHub = new HubParticipant(_factory, bert.Session.AccessToken!);
        await bertHub.StartAsync();

        var plain = await Assert.ThrowsAsync<HubException>(() =>
            bertHub.SendAsync(RealtimeNames.HubMethods.ToggleReaction, sent.Id, false, "🎉"));
        Assert.Contains("encryption_required", plain.Message);
        var onPublic = await Assert.ThrowsAsync<HubException>(() =>
            bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, open.Id, false, TestEnvelopes.For(bert.UserId)));
        Assert.Contains("encrypted_content_invalid", onPublic.Message);

        var envelope = await bert.E2ee.EncryptRoomReactionAsync(channelId, nonce, "🎉");
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, sent.Id, false, envelope);
        await bertHub.SendAsync(RealtimeNames.HubMethods.ToggleReaction, open.Id, false, "👀");

        var stored = Assert.Single((await anna.Api.GetMessagesAsync(channelId)).Messages);
        var sealedReaction = Assert.Single(stored.EncryptedReactions!);
        Assert.Equal("🎉", (await anna.E2ee.TryDecryptRoomReactionAsync(channelId, sealedReaction.UserId, sealedReaction.EncryptedContent, sealedReaction.UpdatedAt, stored.ClientNonce))?.Emoji);
        var lobbyMessage = Assert.Single((await anna.Api.GetMessagesAsync(lobby.Id)).Messages, message => message.Id == open.Id);
        Assert.Equal("👀", Assert.Single(lobbyMessage.Reactions!).Emoji);
    }
}
