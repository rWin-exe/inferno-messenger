using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Disappearing messages on the real server: the timer a member signs, the
/// history of its changes, the time the server gives every message sent
/// under it, the sweep that deletes messages with their files and
/// reactions, and the sender keys that go once nothing names them any more.
/// </summary>
public sealed class DisappearingMessageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Either_participant_sets_the_timer_of_a_whisper_and_every_device_of_both_hears_of_it()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, carl) = await MembersAsync(factory);
        using var _ = anna;
        using var __ = bert;
        using var ___ = carl;
        var whisper = await WhisperAsync(anna, bert.Id);

        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        await using var annasOtherDevice = new HubParticipant(factory, anna.Auth.AccessToken);
        var toBert = bertHub.Expect<DisappearingTimerChangedDto>(RealtimeNames.ClientEvents.DisappearingTimerChanged);
        var toAnna = annasOtherDevice.Expect<DisappearingTimerChangedDto>(RealtimeNames.ClientEvents.DisappearingTimerChanged);
        var offToAnna = annasOtherDevice.Expect<DisappearingTimerChangedDto>(
            RealtimeNames.ClientEvents.DisappearingTimerChanged,
            change => change.Timer.Seconds == InfernoDisappearing.Off);
        await bertHub.StartAsync();
        await annasOtherDevice.StartAsync();

        var hour = await SetTimerAsync(anna, whisper.Id, isWhisper: true, 3600);
        var told = await toBert.Task.WaitAsync(Timeout);
        Assert.Equal((whisper.Id, true, hour), (told.ConversationId, told.IsWhisper, told.Timer));
        Assert.True(DisappearingTimerCrypto.Verify(anna.Identity.PublicKey, whisper.Id, true, told.Timer));
        Assert.Equal(hour, (await toAnna.Task.WaitAsync(Timeout)).Timer);
        Assert.Equal(hour, (await ConversationAsync(bert, whisper.Id)).Timer);

        // Bert switches it off again, later.
        var off = await SetTimerAsync(bert, whisper.Id, isWhisper: true, InfernoDisappearing.Off, hour.SetAt.AddSeconds(1));
        Assert.Equal(off, (await offToAnna.Task.WaitAsync(Timeout)).Timer);
        Assert.Equal(off, (await ConversationAsync(anna, whisper.Id)).Timer);

        // Somebody outside learns nothing about the conversation.
        await ExpectRefusedAsync(
            carl,
            whisper.Id,
            isWhisper: true,
            Sign(carl, whisper.Id, isWhisper: true, 300, off.SetAt.AddSeconds(1)),
            HttpStatusCode.NotFound,
            "whisper_not_found");
        Assert.Equal(off, (await ConversationAsync(bert, whisper.Id)).Timer);
    }

    [Fact]
    public async Task Only_the_owner_sets_the_timer_of_a_private_room_and_a_public_room_has_none()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, carl) = await MembersAsync(factory);
        using var _ = anna;
        using var __ = bert;
        using var ___ = carl;
        var room = await PrivateRoomAsync(anna, bert);

        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        var toBert = bertHub.Expect<DisappearingTimerChangedDto>(RealtimeNames.ClientEvents.DisappearingTimerChanged);
        await bertHub.StartAsync();

        var fiveMinutes = await SetTimerAsync(anna, room.Id, isWhisper: false, 300);
        var told = await toBert.Task.WaitAsync(Timeout);
        Assert.Equal((room.Id, false, fiveMinutes), (told.ConversationId, told.IsWhisper, told.Timer));
        var listed = await TestHttp.GetChannelsAsync(bert.Client);
        Assert.Equal(fiveMinutes, listed.Single(channel => channel.Id == room.Id).Timer);
        Assert.All(listed.Where(channel => !channel.IsPrivate), channel => Assert.Null(channel.Timer));

        // A member is not the owner, not even with a timer of his own.
        await ExpectRefusedAsync(
            bert,
            room.Id,
            isWhisper: false,
            Sign(bert, room.Id, isWhisper: false, 3600, fiveMinutes.SetAt.AddSeconds(1)),
            HttpStatusCode.Forbidden,
            "forbidden");

        // Somebody outside learns nothing about the room.
        await ExpectRefusedAsync(
            carl,
            room.Id,
            isWhisper: false,
            Sign(carl, room.Id, isWhisper: false, 3600, fiveMinutes.SetAt.AddSeconds(1)),
            HttpStatusCode.NotFound,
            "channel_not_found");

        // Everyone reads a public room, now and later.
        var lobby = listed.First(channel => !channel.IsPrivate);
        await ExpectRefusedAsync(
            anna,
            lobby.Id,
            isWhisper: false,
            Sign(anna, lobby.Id, isWhisper: false, 300, fiveMinutes.SetAt.AddSeconds(1)),
            HttpStatusCode.BadRequest,
            "timer_private_only");

        Assert.Equal(fiveMinutes, (await TestHttp.GetChannelsAsync(anna.Client)).Single(channel => channel.Id == room.Id).Timer);
    }

    [Fact]
    public async Task A_timer_counts_only_signed_by_its_setter_for_this_conversation_newer_and_one_of_the_choices()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, carl) = await MembersAsync(factory, carlHasDevice: false);
        using var _ = anna;
        using var __ = bert;
        using var ___ = carl;
        var whisper = await WhisperAsync(anna, bert.Id);
        var now = DateTimeOffset.UtcNow;
        var valid = Sign(anna, whisper.Id, isWhisper: true, 3600, now);

        // Not signed by the setter's identity, or not for exactly this.
        var otherKey = DisappearingTimerCrypto.Sign(AccountIdentityCrypto.Generate().PrivateKey, whisper.Id, true, bert.Id, 3600, now);
        await ExpectRefusedAsync(bert, whisper.Id, true, otherKey, HttpStatusCode.BadRequest, "timer_signature_invalid");
        var bertsHour = Sign(bert, whisper.Id, isWhisper: true, 3600, now);
        await ExpectRefusedAsync(bert, whisper.Id, true, bertsHour with { Seconds = 300 }, HttpStatusCode.BadRequest, "timer_signature_invalid");
        await ExpectRefusedAsync(bert, whisper.Id, true, Sign(bert, whisper.Id, isWhisper: false, 3600, now), HttpStatusCode.BadRequest, "timer_signature_invalid");
        await ExpectRefusedAsync(bert, whisper.Id, true, Sign(bert, Guid.NewGuid(), isWhisper: true, 3600, now), HttpStatusCode.BadRequest, "timer_signature_invalid");

        // Not one of the choices, not in the sender's own name, or nothing at all.
        await ExpectRefusedAsync(anna, whisper.Id, true, valid with { Seconds = 42 }, HttpStatusCode.BadRequest, "timer_invalid");
        await ExpectRefusedAsync(anna, whisper.Id, true, bertsHour, HttpStatusCode.BadRequest, "timer_invalid");
        await ExpectRefusedAsync(anna, whisper.Id, true, null, HttpStatusCode.BadRequest, "timer_invalid");

        // Set ahead of the server's clock by more than it allows.
        await ExpectRefusedAsync(
            anna,
            whisper.Id,
            true,
            Sign(anna, whisper.Id, isWhisper: true, 3600, now + InfernoDisappearing.MaxClockSkew + TimeSpan.FromMinutes(1)),
            HttpStatusCode.Conflict,
            "timer_clock_ahead");
        Assert.Null((await ConversationAsync(anna, whisper.Id)).Timer);

        using (var stored = await PutTimerAsync(anna, whisper.Id, true, valid))
        {
            Assert.Equal(HttpStatusCode.NoContent, stored.StatusCode);
        }

        // The same setting again, one set at the same time or earlier does not replace it.
        await ExpectRefusedAsync(anna, whisper.Id, true, valid, HttpStatusCode.Conflict, "timer_outdated");
        await ExpectRefusedAsync(bert, whisper.Id, true, Sign(bert, whisper.Id, isWhisper: true, InfernoDisappearing.Off, now), HttpStatusCode.Conflict, "timer_outdated");
        await ExpectRefusedAsync(bert, whisper.Id, true, Sign(bert, whisper.Id, isWhisper: true, 300, now.AddMinutes(-1)), HttpStatusCode.Conflict, "timer_outdated");
        Assert.Equal(valid, (await ConversationAsync(bert, whisper.Id)).Timer);

        // Without an account identity nothing is signed.
        var withCarl = await WhisperAsync(anna, carl.Id);
        await ExpectRefusedAsync(carl, withCarl.Id, true, Sign(carl, withCarl.Id, isWhisper: true, 300, now), HttpStatusCode.BadRequest, "timer_signature_invalid");
    }

    [Fact]
    public async Task Every_change_of_the_timer_is_kept_and_read_oldest_first_by_who_reads_the_conversation()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, carl) = await MembersAsync(factory);
        using var _ = anna;
        using var __ = bert;
        using var ___ = carl;
        var whisper = await WhisperAsync(anna, bert.Id);
        var room = await PrivateRoomAsync(anna, bert);
        Assert.Empty(await TimerChangesAsync(bert, whisper.Id, isWhisper: true));

        // Either participant, in turn; a change refused is not kept.
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var hour = await SetTimerAsync(anna, whisper.Id, isWhisper: true, 3600, start);
        var off = await SetTimerAsync(bert, whisper.Id, isWhisper: true, InfernoDisappearing.Off, start.AddSeconds(1));
        await ExpectRefusedAsync(
            anna,
            whisper.Id,
            isWhisper: true,
            Sign(anna, whisper.Id, isWhisper: true, 300, start.AddMilliseconds(500)),
            HttpStatusCode.Conflict,
            "timer_outdated");
        var fiveMinutes = await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300, start.AddSeconds(2));

        var changes = await TimerChangesAsync(bert, whisper.Id, isWhisper: true);
        Assert.Equal([hour, off, fiveMinutes], changes.Select(change => change.Timer));
        Assert.Equal(
            [anna.Auth.User.DisplayName, bert.Auth.User.DisplayName, anna.Auth.User.DisplayName],
            changes.Select(change => change.SetByName));
        Assert.All(changes, change => Assert.True(DisappearingTimerCrypto.Verify(
            TestDevices.IdentityOf(change.Timer.SetByUserId).PublicKey, whisper.Id, true, change.Timer)));
        Assert.Equal(changes, await TimerChangesAsync(anna, whisper.Id, isWhisper: true));

        // Who cannot read the whisper's messages learns nothing of it here either.
        await ExpectChangesRefusedAsync(carl, $"/api/whispers/{whisper.Id}", HttpStatusCode.NotFound, "whisper_not_found");
        await ExpectChangesRefusedAsync(carl, $"/api/whispers/{Guid.NewGuid()}", HttpStatusCode.NotFound, "whisper_not_found");

        // In a private room only the owner changes it; every member reads it.
        var day = await SetTimerAsync(anna, room.Id, isWhisper: false, 86_400, start);
        await ExpectRefusedAsync(
            bert,
            room.Id,
            isWhisper: false,
            Sign(bert, room.Id, isWhisper: false, 300, start.AddSeconds(1)),
            HttpStatusCode.Forbidden,
            "forbidden");
        var roomOff = await SetTimerAsync(anna, room.Id, isWhisper: false, InfernoDisappearing.Off, start.AddSeconds(2));
        var roomChanges = await TimerChangesAsync(bert, room.Id, isWhisper: false);
        Assert.Equal([day, roomOff], roomChanges.Select(change => change.Timer));
        Assert.Equal(roomChanges, await TimerChangesAsync(anna, room.Id, isWhisper: false));
        Assert.Equal(3, (await TimerChangesAsync(bert, whisper.Id, isWhisper: true)).Count);

        await ExpectChangesRefusedAsync(carl, $"/api/channels/{room.Id}", HttpStatusCode.Forbidden, "forbidden");
        await ExpectChangesRefusedAsync(carl, $"/api/channels/{Guid.NewGuid()}", HttpStatusCode.NotFound, "channel_not_found");

        // A public room has no timer.
        var lobby = (await TestHttp.GetChannelsAsync(carl.Client)).First(channel => !channel.IsPrivate);
        Assert.Empty(await TimerChangesAsync(carl, lobby.Id, isWhisper: false));
    }

    [Fact]
    public async Task The_newest_changes_are_read_as_many_as_the_history_keeps()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        var oldest = await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300, DateTimeOffset.UtcNow.AddHours(-1));

        // More than the history keeps, written as the server writes them.
        var stored = Enumerable.Range(1, InfernoDisappearing.TimerHistoryLimit)
            .Select(step => Sign(anna, whisper.Id, isWhisper: true, step % 2 == 0 ? 300 : 3600, oldest.SetAt.AddSeconds(step)))
            .ToArray();
        await QueryAsync(factory, async db =>
        {
            db.TimerChanges.AddRange(stored.Select(timer => DisappearingTimers.Record(timer, directConversationId: whisper.Id)));
            return await db.SaveChangesAsync();
        });

        var changes = await TimerChangesAsync(bert, whisper.Id, isWhisper: true);
        Assert.Equal(stored, changes.Select(change => change.Timer));
    }

    [Fact]
    public async Task The_changes_go_with_their_conversation_and_with_the_retention_of_its_kind()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, carl) = await MembersAsync(factory);
        using var _ = anna;
        using var __ = bert;
        using var ___ = carl;
        var whisper = await WhisperAsync(anna, bert.Id);
        var otherWhisper = await WhisperAsync(anna, carl.Id);
        var room = await PrivateRoomAsync(anna, bert);
        var otherRoom = (await TestRooms.CreateAsync(anna.Client, anna.Auth, "Keller", "bald weg")).Room;

        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var whisperChanges = new[]
        {
            await SetTimerAsync(anna, whisper.Id, isWhisper: true, 3600, start),
            await SetTimerAsync(bert, whisper.Id, isWhisper: true, 300, start.AddSeconds(1)),
            await SetTimerAsync(anna, whisper.Id, isWhisper: true, InfernoDisappearing.Off, start.AddSeconds(2))
        };
        var roomChanges = new[]
        {
            await SetTimerAsync(anna, room.Id, isWhisper: false, 86_400, start),
            await SetTimerAsync(anna, room.Id, isWhisper: false, 300, start.AddSeconds(1))
        };
        await SetTimerAsync(anna, otherWhisper.Id, isWhisper: true, 300, start);
        await SetTimerAsync(anna, otherRoom.Id, isWhisper: false, 300, start);
        Assert.Equal(7, await QueryAsync(factory, db => db.TimerChanges.CountAsync()));

        // A deleted room takes its changes along, and so does a whisper (it
        // goes with an account).
        using (var deleted = await anna.Client.DeleteAsync($"/api/channels/{otherRoom.Id}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        await QueryAsync(factory, db => db.DirectConversations.Where(conversation => conversation.Id == otherWhisper.Id).ExecuteDeleteAsync());
        Assert.False(await QueryAsync(factory, db => db.TimerChanges.AnyAsync(change =>
            change.ChannelId == otherRoom.Id || change.DirectConversationId == otherWhisper.Id)));
        Assert.Equal(5, await QueryAsync(factory, db => db.TimerChanges.CountAsync()));

        // Changes as old as the messages retention removes: a room's after
        // ChatDays, a whisper's after WhisperDays.
        var now = DateTimeOffset.UtcNow;
        await AgeChangeAsync(factory, room.Id, roomChanges[0], now.AddDays(-10));
        await AgeChangeAsync(factory, whisper.Id, whisperChanges[0], now.AddDays(-20));
        await AgeChangeAsync(factory, whisper.Id, whisperChanges[1], now.AddDays(-10));

        // Without retention nothing goes.
        await RetentionAsync(factory, chatDays: 0, whisperDays: 0);
        Assert.Equal(5, await QueryAsync(factory, db => db.TimerChanges.CountAsync()));

        await RetentionAsync(factory, chatDays: 7, whisperDays: 14);
        Assert.Equal(
            [roomChanges[1]],
            (await TimerChangesAsync(bert, room.Id, isWhisper: false)).Select(change => change.Timer));
        Assert.Equal(
            [(300, bert.Id), (InfernoDisappearing.Off, anna.Id)],
            (await TimerChangesAsync(bert, whisper.Id, isWhisper: true)).Select(change => (change.Timer.Seconds, change.Timer.SetByUserId)));
    }

    [Fact]
    public async Task A_message_gets_the_time_of_its_conversation_whoever_sends_it_and_however()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        var room = await PrivateRoomAsync(anna, bert);
        var lobby = (await TestHttp.GetChannelsAsync(anna.Client)).First(channel => !channel.IsPrivate);
        await using var annaHub = new HubParticipant(factory, anna.Auth.AccessToken);
        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        // Without a timer nothing disappears.
        var lasting = await SendWhisperAsync(anna, whisper.Id);
        Assert.Null(lasting.ExpiresAt);

        await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300);
        await SetTimerAsync(anna, room.Id, isWhisper: false, 3600);

        var keyId = Guid.NewGuid();
        var overHttp = await SendWhisperAsync(anna, whisper.Id, keyId);
        Assert.Equal(overHttp.SentAt.AddMinutes(5), overHttp.ExpiresAt);
        var overHub = await SendWhisperOverHubAsync(bertHub, bert, whisper.Id);
        Assert.Equal(overHub.SentAt.AddMinutes(5), overHub.ExpiresAt);

        var roomKey = Guid.NewGuid();
        var inRoom = await SendRoomMessageAsync(anna, room.Id, roomKey);
        Assert.Equal(inRoom.SentAt.AddHours(1), inRoom.ExpiresAt);
        var inRoomOverHub = await SendRoomMessageOverHubAsync(bertHub, bert, room.Id);
        Assert.Equal(inRoomOverHub.SentAt.AddHours(1), inRoomOverHub.ExpiresAt);

        using (var open = await anna.Client.PostAsJsonAsync(
                   $"/api/channels/{lobby.Id}/messages",
                   new QuickReplyRequest("open to all", Guid.NewGuid().ToString("N"))))
        {
            open.EnsureSuccessStatusCode();
            Assert.Null((await InfernoServerFactory.ReadJsonAsync<MessageDto>(open)).ExpiresAt);
        }

        // The history says the same.
        var history = await bert.Client.GetFromJsonAsync<WhisperPageDto>($"/api/whispers/{whisper.Id}/messages");
        Assert.Equal(
            [lasting.ExpiresAt, overHttp.ExpiresAt, overHub.ExpiresAt],
            history!.Messages.Select(message => message.ExpiresAt));
        var roomHistory = await bert.Client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.Equal(
            [inRoom.ExpiresAt, inRoomOverHub.ExpiresAt],
            roomHistory!.Messages.Select(message => message.ExpiresAt));

        // The server keeps which key each envelope names. An edit under a
        // newer key moves the message to that key, not to a new time.
        Assert.Equal(keyId, await QueryAsync(factory, db => db.DirectMessages.Where(message => message.Id == overHttp.Id).Select(message => message.SenderKeyId).SingleAsync()));
        Assert.Equal(roomKey, await QueryAsync(factory, db => db.Messages.Where(message => message.Id == inRoom.Id).Select(message => message.SenderKeyId).SingleAsync()));
        var editKey = Guid.NewGuid();
        var edited = annaHub.Expect<WhisperMessageDto>(RealtimeNames.ClientEvents.WhisperEdited);
        await annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, overHttp.Id, TestEnvelopes.For(anna.Id, editKey));
        Assert.Equal(overHttp.ExpiresAt, (await edited.Task.WaitAsync(Timeout)).ExpiresAt);
        var stored = await QueryAsync(factory, db => db.DirectMessages.AsNoTracking().SingleAsync(message => message.Id == overHttp.Id));
        Assert.Equal(editKey, stored.SenderKeyId);
        Assert.Equal(overHttp.ExpiresAt, stored.ExpiresAt);

        var reactionKey = Guid.NewGuid();
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, overHttp.Id, true, TestEnvelopes.For(bert.Id, reactionKey));
        Assert.Equal(reactionKey, await QueryAsync(factory, db => db.MessageReactions.Where(reaction => reaction.MessageId == overHttp.Id).Select(reaction => reaction.SenderKeyId).SingleAsync()));
    }

    [Fact]
    public async Task The_sweep_deletes_what_disappeared_with_its_files_and_reactions_and_keeps_the_rest()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        var room = await PrivateRoomAsync(anna, bert);
        await using var annaHub = new HubParticipant(factory, anna.Auth.AccessToken);
        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        // Sent before there was a timer: they stay.
        var keptWhisper = await SendWhisperAsync(anna, whisper.Id);
        var keptRoomMessage = await SendRoomMessageAsync(anna, room.Id);

        var timer = await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300);
        await SetTimerAsync(anna, room.Id, isWhisper: false, 300);
        var whisperFile = await UploadAsync(anna);
        var roomFile = await UploadAsync(anna);
        var doomedWhisper = await SendWhisperOverHubAsync(annaHub, anna, whisper.Id, whisperFile.Id);
        var doomedRoomMessage = await SendRoomMessageOverHubAsync(annaHub, anna, room.Id, roomFile.Id);
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, doomedWhisper.Id, true, TestEnvelopes.For(bert.Id));
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, doomedRoomMessage.Id, false, TestEnvelopes.For(bert.Id));
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, keptWhisper.Id, true, TestEnvelopes.For(bert.Id));

        // A reply that stays (the timer is off again) to one that goes.
        await SetTimerAsync(bert, whisper.Id, isWhisper: true, InfernoDisappearing.Off, timer.SetAt.AddSeconds(1));
        var reply = await SendWhisperAsync(bert, whisper.Id, replyTo: doomedWhisper.Id);
        Assert.Null(reply.ExpiresAt);

        var files = await QueryAsync(factory, db => db.Attachments
            .Where(attachment => attachment.Id == whisperFile.Id || attachment.Id == roomFile.Id)
            .Select(attachment => attachment.StorageName)
            .ToListAsync());
        var paths = files.Select(name => Path.Combine(factory.DataDirectory, "attachments", name)).ToArray();
        Assert.Equal(2, paths.Length);
        Assert.All(paths, path => Assert.True(File.Exists(path)));

        var sweeper = factory.Services.GetRequiredService<DisappearingMessageSweeper>();
        Assert.Equal(0, await sweeper.DeleteExpiredAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(2, await sweeper.DeleteExpiredAsync(DateTimeOffset.UtcNow.AddMinutes(6), CancellationToken.None));

        Assert.Equal(
            new[] { keptWhisper.Id, reply.Id }.Order(),
            (await QueryAsync(factory, db => db.DirectMessages.Select(message => message.Id).ToListAsync())).Order());
        Assert.Equal([keptRoomMessage.Id], await QueryAsync(factory, db => db.Messages.Where(message => message.ChannelId == room.Id).Select(message => message.Id).ToListAsync()));
        Assert.Empty(await QueryAsync(factory, db => db.Attachments.ToListAsync()));
        Assert.All(paths, path => Assert.False(File.Exists(path)));
        Assert.Equal([keptWhisper.Id], await QueryAsync(factory, db => db.MessageReactions.Select(reaction => reaction.MessageId).ToListAsync()));

        // What pointed at a deleted message still loads, and the list shows
        // the newest message left.
        var history = await bert.Client.GetFromJsonAsync<WhisperPageDto>($"/api/whispers/{whisper.Id}/messages");
        Assert.Equal([keptWhisper.Id, reply.Id], history!.Messages.Select(message => message.Id));
        Assert.Equal(doomedWhisper.Id, history.Messages[1].ReplyToMessageId);
        var conversation = await ConversationAsync(anna, whisper.Id);
        Assert.Equal(reply.Id, conversation.LastMessage?.Id);
        Assert.Equal(reply.SentAt, conversation.LastMessageAt);
        var roomHistory = await bert.Client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.Equal([keptRoomMessage.Id], roomHistory!.Messages.Select(message => message.Id));
        using var download = await bert.Client.GetAsync($"/api/attachments/{whisperFile.Id}");
        Assert.Equal("attachment_not_found", await TestHttp.ReadErrorCodeAsync(download));
    }

    [Fact]
    public async Task What_disappeared_is_not_served_even_before_the_sweep_removes_it()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        var room = await PrivateRoomAsync(anna, bert);
        await using var annaHub = new HubParticipant(factory, anna.Auth.AccessToken);
        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        var earlier = await SendWhisperAsync(anna, whisper.Id);
        var earlierInRoom = await SendRoomMessageAsync(anna, room.Id);
        await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300);
        await SetTimerAsync(anna, room.Id, isWhisper: false, 300);
        var file = await UploadAsync(anna);
        var doomed = await SendWhisperOverHubAsync(annaHub, anna, whisper.Id, file.Id);
        var doomedInRoom = await SendRoomMessageAsync(anna, room.Id);

        // The sweep is late: their time is up, they are still stored.
        await QueryAsync(factory, db => db.DirectMessages
            .Where(message => message.Id == doomed.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.ExpiresAt, (DateTimeOffset?)DateTimeOffset.UtcNow.AddSeconds(-1))));
        await QueryAsync(factory, db => db.Messages
            .Where(message => message.Id == doomedInRoom.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.ExpiresAt, (DateTimeOffset?)DateTimeOffset.UtcNow.AddSeconds(-1))));

        var history = await bert.Client.GetFromJsonAsync<WhisperPageDto>($"/api/whispers/{whisper.Id}/messages");
        Assert.Equal([earlier.Id], history!.Messages.Select(message => message.Id));
        var newer = await bert.Client.GetFromJsonAsync<WhisperPageDto>(
            $"/api/whispers/{whisper.Id}/messages?after={Uri.EscapeDataString(earlier.SentAt.ToString("O"))}&afterId={earlier.Id:D}");
        Assert.Empty(newer!.Messages);
        var conversation = await ConversationAsync(bert, whisper.Id);
        Assert.Equal(earlier.Id, conversation.LastMessage?.Id);
        Assert.Equal(earlier.SentAt, conversation.LastMessageAt);
        Assert.Equal(1, conversation.UnreadCount);

        var roomHistory = await bert.Client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.Equal([earlierInRoom.Id], roomHistory!.Messages.Select(message => message.Id));
        var listedRoom = (await TestHttp.GetChannelsAsync(bert.Client)).Single(channel => channel.Id == room.Id);
        Assert.Equal(1, listedRoom.UnreadCount);
        Assert.Equal(earlierInRoom.SentAt, listedRoom.NewestUnreadAt);

        using (var download = await bert.Client.GetAsync($"/api/attachments/{file.Id}"))
        {
            Assert.Equal("attachment_not_found", await TestHttp.ReadErrorCodeAsync(download));
        }

        var reaction = await Assert.ThrowsAsync<HubException>(() =>
            bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, doomed.Id, true, TestEnvelopes.For(bert.Id)));
        Assert.Contains("message_not_found", reaction.Message);
        var edit = await Assert.ThrowsAsync<HubException>(() =>
            annaHub.SendAsync(RealtimeNames.HubMethods.EditWhisper, doomed.Id, TestEnvelopes.For(anna.Id)));
        Assert.Contains("message_not_found", edit.Message);
    }

    [Fact]
    public async Task Shares_and_vault_entries_go_once_nothing_names_their_key_any_more()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        await using var annaHub = new HubParticipant(factory, anna.Auth.AccessToken);
        await using var bertHub = new HubParticipant(factory, bert.Auth.AccessToken);
        await annaHub.StartAsync();
        await bertHub.StartAsync();

        var named = Guid.NewGuid();
        var reacted = Guid.NewGuid();
        var unused = Guid.NewGuid();
        var unusedEphemeral = Guid.NewGuid();
        await PutSharesAsync(anna, whisper.Id, named, [bert]);
        await PutSharesAsync(anna, whisper.Id, unused, [bert]);
        await PutSharesAsync(anna, whisper.Id, unusedEphemeral, [bert], ephemeral: true);
        await PutSharesAsync(bert, whisper.Id, reacted, [anna]);
        var message = await SendWhisperAsync(anna, whisper.Id, named);
        await bertHub.SendAsync(RealtimeNames.HubMethods.SetEncryptedReaction, message.Id, true, TestEnvelopes.For(bert.Id, reacted));
        await PutVaultEntriesAsync(bert, whisper.Id, anna.DeviceId, named, unused);

        var senderKeys = factory.Services.GetRequiredService<SenderKeyService>();
        var vault = factory.Services.GetRequiredService<VaultService>();
        async Task CleanupLaterAsync(TimeSpan later)
        {
            await senderKeys.CleanupAsync(DateTimeOffset.UtcNow + later, CancellationToken.None);
            await vault.CleanupAsync(DateTimeOffset.UtcNow + later, CancellationToken.None);
        }

        // A key nothing names yet may still be written under.
        await CleanupLaterAsync(TimeSpan.FromHours(2));
        Assert.Equal(new[] { named, reacted, unused, unusedEphemeral }.Order(), await ShareKeysAsync(factory));

        // The key of a disappearing conversation is written under for a day at most.
        await CleanupLaterAsync(SenderKeyService.MaxEphemeralKeyUse + TimeSpan.FromMinutes(5));
        Assert.Equal(new[] { named, reacted, unused }.Order(), await ShareKeysAsync(factory));

        // Any other for a week.
        await CleanupLaterAsync(SenderKeyService.MaxKeyUse + TimeSpan.FromMinutes(5));
        Assert.Equal(new[] { named, reacted }.Order(), await ShareKeysAsync(factory));
        Assert.Equal([named], await VaultKeysAsync(factory));

        // The whisper goes, with the reaction: so do their keys.
        await annaHub.SendAsync(RealtimeNames.HubMethods.DeleteWhisper, message.Id);
        await CleanupLaterAsync(SenderKeyService.MaxKeyUse + TimeSpan.FromMinutes(5));
        Assert.Empty(await ShareKeysAsync(factory));
        Assert.Empty(await VaultKeysAsync(factory));
    }

    [Fact]
    public async Task A_key_of_a_disappearing_conversation_stays_ephemeral_and_out_of_the_vault()
    {
        await using var factory = new InfernoServerFactory();
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);

        var ephemeralKey = Guid.NewGuid();
        var root = E2eeV2Crypto.NewChainKey();
        var context = new E2eeSenderKeyContext(whisper.Id, anna.Id, anna.DeviceId, ephemeralKey, E2eeV2Crypto.EphemeralKind("whisper"));
        var bertsKem = TestDevices.KemOf(bert.DeviceId);
        var share = E2eeV2Crypto.WrapSenderKey(root, context, bert.DeviceId, new HybridRecipient(bert.Ecdh.PublicKey, bertsKem.PublicKey));
        using (var put = await anna.Client.PutAsJsonAsync(
                   "/api/e2ee/sender-keys",
                   new PutSenderKeyRequest(whisper.Id, anna.DeviceId, ephemeralKey, [new SenderKeyShareDto(bert.DeviceId, share)], Ephemeral: true)))
        {
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        }

        // Another part of the key cannot make it an ordinary one.
        using (var mixed = await anna.Client.PutAsJsonAsync(
                   "/api/e2ee/sender-keys",
                   new PutSenderKeyRequest(whisper.Id, anna.DeviceId, ephemeralKey, [new SenderKeyShareDto(anna.DeviceId, RandomBase64(E2eeV2Crypto.ShareLength))])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
            Assert.Equal("sender_key_invalid", await TestHttp.ReadErrorCodeAsync(mixed));
        }

        var ordinaryKey = Guid.NewGuid();
        await PutSharesAsync(anna, whisper.Id, ordinaryKey, [bert]);

        using var query = await bert.Client.PostAsJsonAsync(
            "/api/e2ee/sender-keys/query",
            new SenderKeyQueryRequest(
                whisper.Id,
                [new SenderKeyRef(anna.DeviceId, ephemeralKey), new SenderKeyRef(anna.DeviceId, ordinaryKey)],
                [bert.DeviceId]));
        query.EnsureSuccessStatusCode();
        var results = await InfernoServerFactory.ReadJsonAsync<SenderKeyShareResult[]>(query);
        Assert.True(results.Single(result => result.KeyId == ephemeralKey).Ephemeral);
        Assert.False(results.Single(result => result.KeyId == ordinaryKey).Ephemeral);

        // What the flag says, the share is bound to.
        var bertsKeys = new HybridKeys(bert.Ecdh.PrivateKey, bertsKem.PrivateKey);
        var fetched = results.Single(result => result.KeyId == ephemeralKey).Share;
        Assert.Equal(root, E2eeV2Crypto.TryUnwrapSenderKey(fetched, context, bert.DeviceId, bertsKeys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(fetched, context with { Kind = "whisper" }, bert.DeviceId, bertsKeys));

        // Whatever a device sends, the ephemeral key stays out of the vault.
        await PutVaultEntriesAsync(bert, whisper.Id, anna.DeviceId, ephemeralKey, ordinaryKey);
        Assert.Equal([ordinaryKey], await VaultKeysAsync(factory));
    }

    [Fact]
    public async Task The_sweep_runs_on_its_own()
    {
        // Only the sweep's clock runs ahead: tokens and everything else keep
        // the real time.
        var clock = new OffsetClock();
        await using var factory = new InfernoServerFactory(configureServices: services =>
            services.AddSingleton(provider => new DisappearingMessageSweeper(
                provider.GetRequiredService<IDbContextFactory<InfernoDbContext>>(),
                provider.GetRequiredService<AttachmentService>(),
                provider.GetRequiredService<SenderKeyService>(),
                provider.GetRequiredService<VaultService>(),
                clock,
                provider.GetRequiredService<ServerJobStatus>(),
                provider.GetRequiredService<ILogger<DisappearingMessageSweeper>>())
            {
                MessageInterval = TimeSpan.FromMilliseconds(100)
            }));
        var (anna, bert, _) = await MembersAsync(factory);
        using var __ = anna;
        using var ___ = bert;
        var whisper = await WhisperAsync(anna, bert.Id);
        await SetTimerAsync(anna, whisper.Id, isWhisper: true, 300);
        var doomed = await SendWhisperAsync(anna, whisper.Id);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.True(await QueryAsync(factory, db => db.DirectMessages.AnyAsync(message => message.Id == doomed.Id)));

        // Five minutes on, as far as the sweep can tell.
        clock.Offset = TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (await QueryAsync(factory, db => db.DirectMessages.AnyAsync(message => message.Id == doomed.Id)))
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The sweep did not delete the expired whisper.");
            await Task.Delay(50);
        }

        Assert.Null((await ConversationAsync(bert, whisper.Id)).LastMessage);
    }

    /// <summary>A member with an HTTP client and one device the member's account identity certified.</summary>
    private sealed record Member(AuthResponse Auth, HttpClient Client, Guid DeviceId, E2eeKeyPair Ecdh) : IDisposable
    {
        public Guid Id => Auth.User.Id;

        public E2eeKeyPair Identity => TestDevices.IdentityOf(Id);

        public void Dispose() => Client.Dispose();
    }

    private static async Task<(Member Anna, Member Bert, Member Carl)> MembersAsync(
        InfernoServerFactory factory,
        bool carlHasDevice = true)
    {
        var anna = await factory.RegisterFirstAdminAsync("anna");
        var bert = await factory.RegisterInvitedUserAsync(anna.AccessToken, "bert");
        var carl = await factory.RegisterInvitedUserAsync(anna.AccessToken, "carl");
        return (
            await MemberAsync(factory, anna),
            await MemberAsync(factory, bert),
            await MemberAsync(factory, carl, carlHasDevice));
    }

    private static async Task<Member> MemberAsync(InfernoServerFactory factory, AuthResponse auth, bool withDevice = true)
    {
        var member = new Member(auth, factory.CreateClientWithToken(auth.AccessToken), Guid.NewGuid(), E2eeCrypto.GenerateKeyPair());
        if (withDevice)
        {
            // The account's first device brings the account identity along.
            using var registered = await member.Client.PostAsJsonAsync(
                "/api/e2ee/devices",
                TestDevices.Request(auth.User.Id, auth.SessionId, member.DeviceId, "Gerät", member.Ecdh.PublicKey, E2eeCrypto.GenerateSigningKeyPair()));
            registered.EnsureSuccessStatusCode();
        }

        return member;
    }

    private static async Task<WhisperConversationDto> WhisperAsync(Member from, Guid to)
    {
        using var response = await from.Client.PostAsync($"/api/whispers/{to}", null);
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<WhisperConversationDto>(response);
    }

    private static async Task<WhisperConversationDto> ConversationAsync(Member member, Guid conversationId) =>
        (await member.Client.GetFromJsonAsync<WhisperConversationDto[]>("/api/whispers"))!
        .Single(conversation => conversation.Id == conversationId);

    private static async Task<ChannelDto> PrivateRoomAsync(Member owner, Member member)
    {
        var (room, code) = await TestRooms.CreateAsync(owner.Client, owner.Auth, "Bunker", "only us");
        await TestRooms.JoinAsync(member.Client, member.Id, code);
        return room;
    }

    private static DisappearingTimerDto Sign(Member member, Guid conversationId, bool isWhisper, int seconds, DateTimeOffset setAt) =>
        DisappearingTimerCrypto.Sign(member.Identity.PrivateKey, conversationId, isWhisper, member.Id, seconds, setAt);

    private static Task<HttpResponseMessage> PutTimerAsync(Member member, Guid conversationId, bool isWhisper, DisappearingTimerDto? timer) =>
        member.Client.PutAsJsonAsync(
            isWhisper ? $"/api/whispers/{conversationId}/timer" : $"/api/channels/{conversationId}/timer",
            timer);

    /// <summary>Signs a timer with the member's identity and sets it.</summary>
    private static async Task<DisappearingTimerDto> SetTimerAsync(
        Member member,
        Guid conversationId,
        bool isWhisper,
        int seconds,
        DateTimeOffset? setAt = null)
    {
        var timer = Sign(member, conversationId, isWhisper, seconds, setAt ?? DateTimeOffset.UtcNow);
        using var response = await PutTimerAsync(member, conversationId, isWhisper, timer);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return timer;
    }

    private static async Task<IReadOnlyList<DisappearingTimerChangeDto>> TimerChangesAsync(Member member, Guid conversationId, bool isWhisper)
    {
        using var response = await member.Client.GetAsync(
            isWhisper ? $"/api/whispers/{conversationId}/timer/changes" : $"/api/channels/{conversationId}/timer/changes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await InfernoServerFactory.ReadJsonAsync<DisappearingTimerChangeDto[]>(response);
    }

    /// <summary>
    /// The changes of a conversation are refused as its messages are, with
    /// the same code.
    /// </summary>
    /// <param name="conversation">"/api/whispers/{id}" or "/api/channels/{id}".</param>
    private static async Task ExpectChangesRefusedAsync(Member member, string conversation, HttpStatusCode status, string code)
    {
        using (var changes = await member.Client.GetAsync($"{conversation}/timer/changes"))
        {
            Assert.Equal(status, changes.StatusCode);
            Assert.Equal(code, await TestHttp.ReadErrorCodeAsync(changes));
        }

        using var messages = await member.Client.GetAsync($"{conversation}/messages");
        Assert.False(messages.IsSuccessStatusCode);
        Assert.Equal(code, await TestHttp.ReadErrorCodeAsync(messages));
    }

    /// <summary>Moves a stored change back in time, as if it had been made then.</summary>
    private static async Task AgeChangeAsync(InfernoServerFactory factory, Guid conversationId, DisappearingTimerDto change, DateTimeOffset setAt) =>
        Assert.Equal(1, await QueryAsync(factory, db => db.TimerChanges
            .Where(stored => (stored.DirectConversationId == conversationId || stored.ChannelId == conversationId) &&
                             stored.SetBy == change.SetByUserId &&
                             stored.SetAt == change.SetAt)
            .ExecuteUpdateAsync(setters => setters.SetProperty(stored => stored.SetAt, setAt))));

    /// <summary>One sweep of the retention with these settings, as the server runs it.</summary>
    private static Task RetentionAsync(InfernoServerFactory factory, int chatDays, int whisperDays) =>
        new RetentionService(
                factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>(),
                new InfernoOptions
                {
                    DataDirectory = factory.DataDirectory,
                    Retention = new RetentionOptions { ChatDays = chatDays, WhisperDays = whisperDays }
                },
                TimeProvider.System,
                factory.Services.GetRequiredService<AttachmentService>(),
                factory.Services.GetRequiredService<ServerJobStatus>(),
                factory.Services.GetRequiredService<ILogger<RetentionService>>())
            .SweepAsync(CancellationToken.None);

    private static async Task ExpectRefusedAsync(
        Member member,
        Guid conversationId,
        bool isWhisper,
        DisappearingTimerDto? timer,
        HttpStatusCode status,
        string code)
    {
        using var response = await PutTimerAsync(member, conversationId, isWhisper, timer);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await TestHttp.ReadErrorCodeAsync(response));
    }

    private static async Task<WhisperMessageDto> SendWhisperAsync(
        Member author,
        Guid conversationId,
        Guid? keyId = null,
        Guid? replyTo = null)
    {
        using var response = await author.Client.PostAsJsonAsync(
            $"/api/whispers/{conversationId}/messages",
            new QuickReplyRequest(
                string.Empty,
                Guid.NewGuid().ToString("N"),
                TestEnvelopes.For(author.Id, keyId ?? Guid.NewGuid()),
                replyTo));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<WhisperMessageDto>(response);
    }

    private static async Task<MessageDto> SendRoomMessageAsync(Member author, Guid channelId, Guid? keyId = null)
    {
        using var response = await author.Client.PostAsJsonAsync(
            $"/api/channels/{channelId}/messages",
            new QuickReplyRequest(string.Empty, Guid.NewGuid().ToString("N"), TestEnvelopes.For(author.Id, keyId ?? Guid.NewGuid())));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<MessageDto>(response);
    }

    private static async Task<WhisperMessageDto> SendWhisperOverHubAsync(
        HubParticipant hub,
        Member author,
        Guid conversationId,
        Guid? attachmentId = null)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var received = hub.Expect<WhisperMessageDto>(RealtimeNames.ClientEvents.ReceiveWhisper, message => message.ClientNonce == nonce);
        await hub.SendAsync(
            RealtimeNames.HubMethods.SendWhisper,
            conversationId,
            string.Empty,
            nonce,
            attachmentId is { } id ? new[] { id } : null,
            TestEnvelopes.For(author.Id),
            null);
        return await received.Task.WaitAsync(Timeout);
    }

    private static async Task<MessageDto> SendRoomMessageOverHubAsync(
        HubParticipant hub,
        Member author,
        Guid channelId,
        Guid? attachmentId = null)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var received = hub.Expect<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage, message => message.ClientNonce == nonce);
        await hub.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            channelId,
            string.Empty,
            nonce,
            attachmentId is { } id ? new[] { id } : null,
            TestEnvelopes.For(author.Id),
            null);
        return await received.Task.WaitAsync(Timeout);
    }

    private static async Task<AttachmentDto> UploadAsync(Member member)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(RandomNumberGenerator.GetBytes(4096)), "file", "attachment.bin" }
        };
        using var response = await member.Client.PostAsync("/api/attachments", form);
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<AttachmentDto>(response);
    }

    /// <summary>Shares of a key for one device of each recipient; the server only checks their length.</summary>
    private static async Task PutSharesAsync(
        Member sender,
        Guid conversationId,
        Guid keyId,
        IEnumerable<Member> recipients,
        bool ephemeral = false)
    {
        using var response = await sender.Client.PutAsJsonAsync(
            "/api/e2ee/sender-keys",
            new PutSenderKeyRequest(
                conversationId,
                sender.DeviceId,
                keyId,
                recipients.Select(recipient => new SenderKeyShareDto(recipient.DeviceId, RandomBase64(E2eeV2Crypto.ShareLength))).ToArray(),
                ephemeral));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task PutVaultEntriesAsync(Member owner, Guid conversationId, Guid senderDeviceId, params Guid[] keyIds)
    {
        using var response = await owner.Client.PutAsJsonAsync(
            "/api/e2ee/vault/entries",
            new PutVaultEntriesRequest(
                owner.DeviceId,
                keyIds.Select(keyId => new VaultEntryDto(conversationId, senderDeviceId, keyId, 1, RandomBase64(AccountVaultCrypto.EntryLength))).ToArray()));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static string RandomBase64(int length)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(length / 4 * 3));
        Assert.Equal(length, value.Length);
        return value;
    }

    private static async Task<IEnumerable<Guid>> ShareKeysAsync(InfernoServerFactory factory) =>
        (await QueryAsync(factory, db => db.SenderKeyShares.Select(share => share.KeyId).Distinct().ToListAsync())).Order();

    private static async Task<IEnumerable<Guid>> VaultKeysAsync(InfernoServerFactory factory) =>
        (await QueryAsync(factory, db => db.VaultEntries.Select(entry => entry.KeyId).Distinct().ToListAsync())).Order();

    private static async Task<T> QueryAsync<T>(InfernoServerFactory factory, Func<InfernoDbContext, Task<T>> query)
    {
        await using var db = await factory.Services
            .GetRequiredService<IDbContextFactory<InfernoDbContext>>()
            .CreateDbContextAsync();
        return await query(db);
    }

    private sealed class OffsetClock : TimeProvider
    {
        private long _offsetTicks;

        public TimeSpan Offset
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
            set => Interlocked.Exchange(ref _offsetTicks, value.Ticks);
        }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }
}
