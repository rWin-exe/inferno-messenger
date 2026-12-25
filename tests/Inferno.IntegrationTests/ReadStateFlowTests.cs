using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Read states over the real hub: watermarks (MarkReadUpTo) and batches
/// (MarkReadMany).
/// </summary>
public sealed class ReadStateFlowTests
{
    [Fact]
    public async Task A_read_watermark_covers_only_the_messages_that_were_shown()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "reader");
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(adminClient))[0];

        await using var sender = new HubParticipant(factory, admin.AccessToken);
        await using var reader = new HubParticipant(factory, member.AccessToken);
        var first = reader.Expect<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage, message => message.Content == "first");
        var second = reader.Expect<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage, message => message.Content == "second");
        var readState = reader.Expect<ReadStateDto>(RealtimeNames.ClientEvents.ReadStateChanged);
        await sender.StartAsync();
        await reader.StartAsync();

        await sender.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "first", Guid.NewGuid().ToString("N"), null, null, null);
        var shown = await first.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await sender.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "second", Guid.NewGuid().ToString("N"), null, null, null);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // The reader had only shown the first message when it pushed.
        await reader.SendAsync(RealtimeNames.HubMethods.MarkReadUpTo, room.Id, false, shown.SentAt);

        var stored = await readState.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(shown.SentAt, stored.LastReadAt);
        var channel = Assert.Single(await TestHttp.GetChannelsAsync(memberClient), item => item.Id == room.Id);
        Assert.Equal(1, channel.UnreadCount);
    }

    [Fact]
    public async Task Many_rooms_are_marked_read_in_one_call()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "batcher");
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        var rooms = await TestHttp.GetChannelsAsync(adminClient);

        await using var sender = new HubParticipant(factory, admin.AccessToken);
        await using var reader = new HubParticipant(factory, member.AccessToken);
        var lastMessage = reader.Expect<MessageDto>(
            RealtimeNames.ClientEvents.ReceiveMessage,
            message => message.ChannelId == rooms[^1].Id);
        await sender.StartAsync();
        await reader.StartAsync();
        foreach (var room in rooms)
        {
            await sender.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "unread", Guid.NewGuid().ToString("N"), null, null, null);
        }

        await lastMessage.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.All(await TestHttp.GetChannelsAsync(memberClient), channel => Assert.Equal(1, channel.UnreadCount));

        await reader.SendAsync(
            RealtimeNames.HubMethods.MarkReadMany,
            (object)rooms.Select(room => new ReadMarkDto(room.Id, false, null)).ToArray());

        Assert.All(await TestHttp.GetChannelsAsync(memberClient), channel => Assert.Equal(0, channel.UnreadCount));
    }

    [Fact]
    public async Task An_oversized_batch_is_refused()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();

        var marks = Enumerable.Range(0, RealtimeLimits.MaxReadMarksPerCall + 1)
            .Select(_ => new ReadMarkDto(Guid.NewGuid(), false, null))
            .ToArray();
        var error = await Assert.ThrowsAsync<HubException>(() => hub.SendAsync(RealtimeNames.HubMethods.MarkReadMany, (object)marks));

        Assert.Contains("read_batch_invalid", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_push_over_the_limit_is_refused_instead_of_dropped()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();

        HubException? refused = null;
        for (var attempt = 0; attempt < 40 && refused is null; attempt++)
        {
            try
            {
                await hub.SendAsync(RealtimeNames.HubMethods.MarkReadUpTo, room.Id, false, DateTimeOffset.UtcNow);
            }
            catch (HubException exception)
            {
                refused = exception;
            }
        }

        Assert.NotNull(refused);
        Assert.Contains("rate_limited", refused.Message, StringComparison.Ordinal);
    }
}
