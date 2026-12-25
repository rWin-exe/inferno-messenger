using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Sending remembers for a moment what the server said about devices and
/// members, and forgets it when this device changes something itself.
/// </summary>
public sealed class SendKeyCacheTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_whisper_right_after_another_asks_the_server_nothing()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);

        await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "eins", ClientNonce.Create());
        anna.Requests.Clear();
        var nonce = ClientNonce.Create();
        var second = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "zwei", nonce);

        Assert.Empty(anna.Requests);
        var read = await bert.E2ee.TryDecryptWhisperAsync(whisper.Id, anna.UserId, second, nonce, DateTimeOffset.UtcNow);
        Assert.Equal("zwei", read?.Text);

        // Once the moment has passed, the server is asked again.
        anna.E2ee.SendKeyClock = () => DateTimeOffset.UtcNow + E2eeService.SendKeyLifetime + TimeSpan.FromSeconds(1);
        await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "drei", ClientNonce.Create());
        Assert.Equal(2, anna.Requests.Count);
    }

    [Fact]
    public async Task A_contact_whose_first_device_just_appeared_can_be_written_to_at_once()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        var bertAccount = await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bertAccount.User.Id);

        await Assert.ThrowsAsync<E2eeException>(() =>
            anna.E2ee.EncryptWhisperAsync(whisper.Id, bertAccount.User.Id, "hallo", ClientNonce.Create()));

        // What was remembered ("no device") must not hold the message back.
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var nonce = ClientNonce.Create();
        var envelope = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "hallo", nonce);

        var read = await bert.E2ee.TryDecryptWhisperAsync(whisper.Id, anna.UserId, envelope, nonce, DateTimeOffset.UtcNow);
        Assert.Equal("hallo", read?.Text);
    }

    [Fact]
    public async Task A_private_room_remembers_its_members_until_this_device_changes_them()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        var roomId = room.Id;

        await anna.E2ee.EncryptRoomMessageAsync(roomId, "eins", ClientNonce.Create());
        anna.Requests.Clear();
        var nonce = ClientNonce.Create();
        var second = await anna.E2ee.EncryptRoomMessageAsync(roomId, "zwei", nonce);

        Assert.Empty(anna.Requests);
        Assert.Equal("zwei", (await ReadAsync(bert, roomId, anna.UserId, second, nonce))?.Text);

        // Anna removes Bert here, as the room's management does.
        await anna.Api.RemoveChannelMemberAsync(roomId, bert.UserId);
        anna.E2ee.ForgetSendKeys(roomId);
        nonce = ClientNonce.Create();
        var third = await anna.E2ee.EncryptRoomMessageAsync(roomId, "drei", nonce);

        Assert.NotEmpty(anna.Requests);
        Assert.Null(await ReadAsync(bert, roomId, anna.UserId, third, nonce));
    }

    private static Task<E2eeWhisperPayload?> ReadAsync(ClientDevice reader, Guid roomId, Guid author, string envelope, string nonce) =>
        reader.E2ee.TryDecryptRoomMessageAsync(roomId, author, envelope, nonce, DateTimeOffset.UtcNow, null);
}
