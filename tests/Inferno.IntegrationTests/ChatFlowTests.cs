using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class ChatFlowTests
{
    [Fact]
    public async Task History_reads_back_and_forth_from_a_message()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        for (var index = 0; index < 5; index++)
        {
            using var sent = await client.PostAsJsonAsync(
                $"/api/channels/{room.Id}/messages",
                new QuickReplyRequest($"Nachricht {index}"));
            sent.EnsureSuccessStatusCode();
        }

        var all = (await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages?limit=50"))!.Messages;
        Assert.Equal(5, all.Count);
        string Cursor(MessageDto message) => Uri.EscapeDataString(message.SentAt.UtcDateTime.ToString("O"));

        // From the second message on: the next two, oldest first, more to come.
        var newer = (await client.GetFromJsonAsync<MessagePageDto>(
            $"/api/channels/{room.Id}/messages?limit=2&after={Cursor(all[1])}&afterId={all[1].Id:D}"))!;
        Assert.Equal([all[2].Id, all[3].Id], newer.Messages.Select(message => message.Id));
        Assert.True(newer.HasMore);
        var last = (await client.GetFromJsonAsync<MessagePageDto>(
            $"/api/channels/{room.Id}/messages?limit=2&after={Cursor(all[3])}&afterId={all[3].Id:D}"))!;
        Assert.Equal([all[4].Id], last.Messages.Select(message => message.Id));
        Assert.False(last.HasMore);

        // And back: the page before the second message.
        var older = (await client.GetFromJsonAsync<MessagePageDto>(
            $"/api/channels/{room.Id}/messages?limit=2&before={Cursor(all[1])}&beforeId={all[1].Id:D}"))!;
        Assert.Equal([all[0].Id], older.Messages.Select(message => message.Id));
        Assert.False(older.HasMore);
    }

    [Fact]
    public async Task A_message_sent_over_signalr_is_broadcast_and_persisted()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        var received = hub.Expect<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage);
        await hub.StartAsync();

        await hub.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            room.Id,
            "hello squad",
            Guid.NewGuid().ToString("N"),
            null,
            null,
            null);

        var delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("hello squad", delivered.Content);
        Assert.Equal(room.Id, delivered.ChannelId);
        Assert.Equal(admin.User.Id, delivered.AuthorId);
        Assert.NotEqual(Guid.Empty, delivered.Id);

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Contains(page.Messages, message => message.Id == delivered.Id && message.Content == "hello squad");
    }

    [Fact]
    public async Task A_quick_reply_can_be_sent_over_the_authenticated_http_endpoint()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        var nonce = Guid.NewGuid().ToString("N");

        using var response = await client.PostAsJsonAsync(
            $"/api/channels/{room.Id}/messages",
            new QuickReplyRequest("quick reply from a notification", nonce));

        response.EnsureSuccessStatusCode();
        var sent = (await response.Content.ReadFromJsonAsync<MessageDto>())!;
        Assert.Equal("quick reply from a notification", sent.Content);
        Assert.Equal(room.Id, sent.ChannelId);

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Contains(page.Messages, message => message.Id == sent.Id);
    }

    [Fact]
    public async Task A_quick_reply_can_be_sent_to_a_whisper_over_http()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "quickreply");
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var conversationResponse = await client.PostAsync(
            $"/api/whispers/{member.User.Id}",
            null);
        conversationResponse.EnsureSuccessStatusCode();
        var conversation = (await conversationResponse.Content.ReadFromJsonAsync<WhisperConversationDto>())!;

        // A whisper carries ciphertext only; the server stores the envelope
        // as it comes and cannot look into it.
        var envelope = TestEnvelopes.For(admin.User.Id);
        using var response = await client.PostAsJsonAsync(
            $"/api/whispers/{conversation.Id}/messages",
            new QuickReplyRequest(string.Empty, Guid.NewGuid().ToString("N"), envelope));

        response.EnsureSuccessStatusCode();
        var sent = (await response.Content.ReadFromJsonAsync<WhisperMessageDto>())!;
        Assert.Equal(envelope, sent.EncryptedContent);
        Assert.Equal(conversation.Id, sent.ConversationId);
    }

    [Fact]
    public async Task A_second_participant_receives_the_same_message_in_real_time()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "squire");

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var sender = new HubParticipant(factory, admin.AccessToken);
        await using var listener = new HubParticipant(factory, member.AccessToken);
        var received = listener.Expect<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage);
        await sender.StartAsync();
        await listener.StartAsync();

        await sender.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            room.Id,
            "anyone up for a round?",
            Guid.NewGuid().ToString("N"),
            null,
            null,
            null);

        var delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("anyone up for a round?", delivered.Content);
        Assert.Equal(admin.User.Id, delivered.AuthorId);
    }

    [Fact]
    public async Task Replaying_the_same_client_nonce_does_not_store_a_second_message()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        var nonce = Guid.NewGuid().ToString("N");

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();

        await hub.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "once", nonce, null, null, null);
        await hub.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "once", nonce, null, null, null);

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Equal(1, page.Messages.Count(message => message.Content == "once"));
    }

    [Fact]
    public async Task Concurrent_duplicate_client_nonces_store_exactly_one_message()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        var nonce = Guid.NewGuid().ToString("N");

        await using var first = new HubParticipant(factory, admin.AccessToken);
        await using var second = new HubParticipant(factory, admin.AccessToken);
        await first.StartAsync();
        await second.StartAsync();

        await Task.WhenAll(
            first.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "once", nonce, null, null, null),
            second.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "once", nonce, null, null, null));

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Single(page.Messages, message => message.Content == "once");
    }

    [Fact]
    public async Task Connecting_delivers_a_presence_snapshot()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        var snapshot = hub.Expect<PresenceSnapshotDto>(RealtimeNames.ClientEvents.PresenceSnapshot);
        await hub.StartAsync();

        var delivered = await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Contains(delivered.Users, user => user.Id == admin.User.Id);
    }

    [Fact]
    public async Task The_history_page_size_is_capped_by_the_configured_limit()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Limits:MessagePageSize"] = "3"
        });
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();
        for (var index = 0; index < 5; index++)
        {
            await hub.SendAsync(
                RealtimeNames.HubMethods.SendMessage,
                room.Id,
                $"message {index}",
                Guid.NewGuid().ToString("N"),
                null,
                null,
                null);
        }

        // Asking for far more than the server allows must still be capped.
        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages?limit=100");

        Assert.NotNull(page);
        Assert.Equal(3, page.Messages.Count);
        Assert.True(page.HasMore, "Older messages must be reported as available.");
    }

    [Fact]
    public async Task An_empty_message_is_rejected_by_the_server()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();

        var exception = await Assert.ThrowsAsync<HubException>(() => hub.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            room.Id,
            "   ",
            Guid.NewGuid().ToString("N"),
            null,
            null,
            null));

        Assert.Equal("message_invalid", HubError.ExtractCode(exception.Message));

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Empty(page.Messages);
    }
}
