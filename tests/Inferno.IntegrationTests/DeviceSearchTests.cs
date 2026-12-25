using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Searching an encrypted conversation on the device, between real clients
/// and the real server: the history is loaded and opened on the device, and
/// the query never goes out.
/// </summary>
public sealed class DeviceSearchTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_whisper_is_searched_on_the_device_across_pages()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);

        // 130 messages, more than one page; stored directly, the way the
        // server would have stored them one by one.
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        var start = DateTimeOffset.UtcNow.AddMinutes(-200);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            for (var index = 0; index < 130; index++)
            {
                var text = index == 7 ? "Geheimtreffen am Hafen" : $"Nachricht {index}";
                var nonce = ClientNonce.Create();
                db.DirectMessages.Add(new DirectMessage
                {
                    Id = Guid.NewGuid(),
                    ConversationId = whisper.Id,
                    AuthorId = anna.UserId,
                    EncryptedContent = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, text, nonce),
                    ClientNonce = nonce,
                    SentAt = start.AddMinutes(index)
                });
            }

            await db.SaveChangesAsync();
        }

        bert.Requests.Clear();
        var search = new ConversationSearch(
            ConversationSearchPages.ForWhisper(bert.Api, bert.E2ee, bert.Session, whisper.Id, anna.UserId));
        var hits = new List<ConversationSearch.Entry>();
        var pages = 0;
        while (!search.IsComplete)
        {
            hits.AddRange(await search.LoadOlderAsync("HAFEN geheim", CancellationToken.None));
            pages++;
        }

        // Pages as large as the server hands them out (50 by default).
        Assert.Equal((130 + bert.Session.Limits.MessagePageSize - 1) / bert.Session.Limits.MessagePageSize, pages);
        Assert.Equal(130, search.Examined);
        var hit = Assert.Single(hits);
        Assert.Equal("Geheimtreffen am Hafen", hit.Text);
        Assert.Equal(start.AddMinutes(7), hit.SentAt);
        Assert.Equal(129, search.Find("nachricht").Count);

        // The server saw history requests only, never a word of the query.
        Assert.NotEmpty(bert.Requests);
        Assert.DoesNotContain(bert.Requests, request =>
            request.Contains("hafen", StringComparison.OrdinalIgnoreCase) ||
            request.Contains("geheim", StringComparison.OrdinalIgnoreCase) ||
            request.Contains("search", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_private_room_is_searched_in_its_newest_version_and_by_file_name()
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
            new QuickReplyRequest(string.Empty, nonce, await bert.E2ee.EncryptRoomMessageAsync(channelId, "Ich bringe Kuchen", nonce)));
        var other = ClientNonce.Create();
        await bert.Api.SendChannelMessageAsync(
            channelId,
            new QuickReplyRequest(string.Empty, other, await bert.E2ee.EncryptRoomMessageAsync(channelId, "Bis später", other)));

        // Bert changes his mind: the search finds what the message says now.
        var shown = await bert.E2ee.TryDecryptRoomMessageAsync(
            channelId, sent.AuthorId, sent.EncryptedContent!, sent.ClientNonce, sent.SentAt, sent.Attachments);
        await using var hub = new HubParticipant(_factory, bert.Session.AccessToken!);
        await hub.StartAsync();
        await hub.SendAsync(
            RealtimeNames.HubMethods.EditEncryptedMessage,
            sent.Id,
            await bert.E2ee.EncryptRoomEditAsync(channelId, shown!, "Ich bringe Torte"));

        var search = new ConversationSearch(ConversationSearchPages.ForRoom(anna.Api, anna.E2ee, anna.Session, channelId));
        var hits = await search.LoadOlderAsync("torte", CancellationToken.None);

        Assert.True(search.IsComplete);
        Assert.Equal(sent.Id, Assert.Single(hits).MessageId);
        Assert.Empty(search.Find("kuchen"));
        Assert.Single(search.Find("später"));
    }
}
