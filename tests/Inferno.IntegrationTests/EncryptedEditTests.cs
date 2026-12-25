using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Editing an encrypted message: its author sends a new envelope for the
/// same message, the server replaces the old one without reading either,
/// and the other side opens it like a new message, bound to exactly that
/// message and newer than what it shows.
/// </summary>
public sealed class EncryptedEditTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_whisper_is_edited_by_its_author_and_read_as_the_newer_revision()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var nonce = ClientNonce.Create();
        var sent = await anna.Api.SendWhisperMessageAsync(
            whisper.Id,
            new QuickReplyRequest(string.Empty, nonce, await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Treffen um acht", nonce)));
        var original = await OpenWhisperAsync(anna, whisper.Id, sent);
        Assert.NotNull(original);
        Assert.Null(original.Revision);

        await using var annaHub = new HubParticipant(_factory, anna.Session.AccessToken!);
        await using var bertHub = new HubParticipant(_factory, bert.Session.AccessToken!);
        var edited = bertHub.Expect<WhisperMessageDto>(RealtimeNames.ClientEvents.WhisperEdited);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        var envelope = await anna.E2ee.EncryptWhisperEditAsync(whisper.Id, bert.UserId, original, "Treffen um neun");
        await annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, envelope);

        // Bert gets the new envelope only; the server could not read it.
        var update = await edited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(sent.Id, update.Id);
        Assert.Equal(envelope, update.EncryptedContent);
        Assert.NotNull(update.EditedAt);
        var read = await OpenWhisperAsync(bert, whisper.Id, update);
        Assert.Equal("Treffen um neun", read?.Text);
        Assert.Equal(1, read?.Revision);
        Assert.Equal(nonce, read?.Nonce);
        Assert.Equal(original.SentAtUnixMs, read?.SentAtUnixMs);

        // The history holds the edit, not the first text.
        var stored = Assert.Single((await bert.Api.GetWhisperMessagesAsync(whisper.Id)).Messages);
        Assert.Equal("Treffen um neun", (await OpenWhisperAsync(bert, whisper.Id, stored))?.Text);

        // A second edit counts on.
        var second = await anna.E2ee.EncryptWhisperEditAsync(whisper.Id, bert.UserId, read!, "Treffen um zehn");
        await annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, second);
        stored = Assert.Single((await bert.Api.GetWhisperMessagesAsync(whisper.Id)).Messages);
        var latest = await OpenWhisperAsync(bert, whisper.Id, stored);
        Assert.Equal(("Treffen um zehn", 2), (latest?.Text, latest?.Revision));
    }

    [Fact]
    public async Task Only_the_author_edits_a_whisper_and_only_with_an_envelope_in_his_name()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var nonce = ClientNonce.Create();
        var sent = await anna.Api.SendWhisperMessageAsync(
            whisper.Id,
            new QuickReplyRequest(string.Empty, nonce, await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "von Anna", nonce)));
        await using var annaHub = new HubParticipant(_factory, anna.Session.AccessToken!);
        await using var bertHub = new HubParticipant(_factory, bert.Session.AccessToken!);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        // The other participant, with an envelope of his own.
        var foreign = await Assert.ThrowsAsync<HubException>(() =>
            bertHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, TestEnvelopes.For(bert.UserId)));
        Assert.Contains("forbidden", foreign.Message);

        // The author, with an envelope naming someone else, or none at all.
        var forged = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, TestEnvelopes.For(bert.UserId)));
        Assert.Contains("encrypted_content_invalid", forged.Message);
        var empty = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, string.Empty));
        Assert.Contains("encryption_required", empty.Message);

        // After a day it stays as it is.
        await MoveSentAtAsync(sent.Id, isWhisper: true, TimeSpan.FromHours(25));
        var late = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, sent.Id, TestEnvelopes.For(anna.UserId)));
        Assert.Contains("edit_window_expired", late.Message);

        var stored = Assert.Single((await bert.Api.GetWhisperMessagesAsync(whisper.Id)).Messages);
        Assert.Equal(sent.EncryptedContent, stored.EncryptedContent);
        Assert.Null(stored.EditedAt);
    }

    [Fact]
    public async Task An_edit_moved_to_another_message_is_not_opened_as_one()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var firstNonce = ClientNonce.Create();
        var first = await anna.Api.SendWhisperMessageAsync(
            whisper.Id,
            new QuickReplyRequest(string.Empty, firstNonce, await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Ja", firstNonce)));
        var secondNonce = ClientNonce.Create();
        var second = await anna.Api.SendWhisperMessageAsync(
            whisper.Id,
            new QuickReplyRequest(string.Empty, secondNonce, await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Nein", secondNonce)));
        var edit = await anna.E2ee.EncryptWhisperEditAsync(
            whisper.Id, bert.UserId, (await OpenWhisperAsync(anna, whisper.Id, first))!, "Ja, gern");

        // A server that hangs the edit of the first message on the second:
        // nonce and signed time give it away.
        var moved = await OpenWhisperAsync(bert, whisper.Id, second with { EncryptedContent = edit, EditedAt = DateTimeOffset.UtcNow });
        Assert.NotNull(moved);
        Assert.False(moved.IsMessage);
        Assert.Equal(AppLocalization.Translate(E2eeService.ReplayedMessageText), moved.Text);

        // Where it belongs, it opens.
        var right = await OpenWhisperAsync(bert, whisper.Id, first with { EncryptedContent = edit, EditedAt = DateTimeOffset.UtcNow });
        Assert.Equal(("Ja, gern", 1), (right?.Text, right?.Revision));
    }

    [Fact]
    public async Task A_message_in_a_private_room_is_edited_by_its_author_but_not_by_a_moderator()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        var channelId = room.Id;
        var nonce = ClientNonce.Create();
        var sent = await bert.Api.SendChannelMessageAsync(
            channelId,
            new QuickReplyRequest(string.Empty, nonce, await bert.E2ee.EncryptRoomMessageAsync(channelId, "Entwurf", nonce)));
        var original = await OpenRoomMessageAsync(bert, sent);
        Assert.Equal("Entwurf", original?.Text);

        await using var annaHub = new HubParticipant(_factory, anna.Session.AccessToken!);
        await using var bertHub = new HubParticipant(_factory, bert.Session.AccessToken!);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        // The administrator can delete Bert's message, not put her words in it:
        // neither as plaintext nor as an envelope of her own.
        var plain = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditMessage, sent.Id, "Admintext"));
        Assert.Contains("encrypted_message_readonly", plain.Message);
        var foreign = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditEncryptedMessage, sent.Id, TestEnvelopes.For(anna.UserId)));
        Assert.Contains("forbidden", foreign.Message);

        var edited = annaHub.Expect<MessageDto>(RealtimeNames.ClientEvents.MessageEdited);
        var envelope = await bert.E2ee.EncryptRoomEditAsync(channelId, original!, "Endfassung");
        await bertHub.SendAsync(RealtimeNames.HubMethods.EditEncryptedMessage, sent.Id, envelope);

        var update = await edited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(envelope, update.EncryptedContent);
        Assert.Equal(string.Empty, update.Content);
        var read = await OpenRoomMessageAsync(anna, update);
        Assert.Equal(("Endfassung", 1), (read?.Text, read?.Revision));
    }

    [Fact]
    public async Task A_message_in_a_public_room_takes_no_envelope_as_an_edit()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var lobby = (await anna.Api.GetChannelsAsync()).First(channel => !channel.IsPrivate);
        var sent = await anna.Api.SendChannelMessageAsync(lobby.Id, new QuickReplyRequest("offen", ClientNonce.Create()));
        await using var hub = new HubParticipant(_factory, admin.AccessToken);
        await hub.StartAsync();

        var refused = await Assert.ThrowsAsync<HubException>(() =>
            hub.SendAsync(RealtimeNames.HubMethods.EditEncryptedMessage, sent.Id, TestEnvelopes.For(anna.UserId)));
        Assert.Contains("encrypted_content_invalid", refused.Message);
    }

    private static Task<E2eeWhisperPayload?> OpenWhisperAsync(ClientDevice device, Guid conversationId, WhisperMessageDto message) =>
        device.E2ee.TryDecryptWhisperAsync(
            conversationId,
            message.AuthorId,
            message.EncryptedContent,
            message.ClientNonce,
            message.SentAt,
            message.Attachments);

    private static Task<E2eeWhisperPayload?> OpenRoomMessageAsync(ClientDevice device, MessageDto message) =>
        device.E2ee.TryDecryptRoomMessageAsync(
            message.ChannelId,
            message.AuthorId,
            message.EncryptedContent!,
            message.ClientNonce,
            message.SentAt,
            message.Attachments);

    private async Task MoveSentAtAsync(Guid messageId, bool isWhisper, TimeSpan back)
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        if (isWhisper)
        {
            var message = await db.DirectMessages.SingleAsync(item => item.Id == messageId);
            message.SentAt -= back;
        }
        else
        {
            var message = await db.Messages.SingleAsync(item => item.Id == messageId);
            message.SentAt -= back;
        }

        await db.SaveChangesAsync();
    }
}
