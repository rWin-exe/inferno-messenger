using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Services;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Rotating receive keys between real clients and the real server: a device
/// replaces its keys weekly, keeps what it still needs open, moves ordinary
/// shares into the vault and lets replaced keys go when nothing is left.
/// </summary>
public sealed class ReceiveKeyRotationTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    private readonly List<string> _directories = [];

    public void Dispose()
    {
        _factory.Dispose();
        foreach (var directory in _directories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task A_rotated_device_reads_old_and_new_messages_and_drops_the_old_keys_later()
    {
        // Bert's profile outlives his first start.
        var bertDirectory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");
        _directories.Add(bertDirectory);
        var (anna, bert, whisper) = await TwoInAWhisperAsync(bertDirectory);
        using var annaDevice = anna;
        var before = await SendAsync(anna, whisper, bert.UserId, "vor der Rotation");
        Assert.Equal("vor der Rotation", (await OpenAsync(bert, whisper, anna.UserId, before))?.Text);
        var oldKey = (await anna.Api.GetUserDeviceKeysAsync(bert.UserId)).Single().PublicKey;

        // A week on: new keys, certified, on the server.
        var start = DateTimeOffset.UtcNow;
        bert.E2ee.ReceiveKeyClock = () => start.AddDays(8);
        await bert.E2ee.MaintainReceiveKeysAsync();
        var listed = (await anna.Api.GetUserDeviceKeysAsync(bert.UserId)).Single();
        Assert.NotEqual(oldKey, listed.PublicKey);
        Assert.True(AccountIdentityCrypto.IsCertified(
            listed.AccountIdentityKey, listed.IdentitySignature, bert.UserId, listed.DeviceId, listed.PublicKey, listed.SigningPublicKey, listed.KemPublicKey));
        Assert.Single(bert.E2ee.RetiredReceiveKeyTimes);

        // The ordinary share went into the vault and off the server.
        Assert.Empty(await bert.Api.GetDeviceSharesAsync(bert.E2ee.DeviceId!.Value, 0, 200));

        anna.E2ee.ForgetSendKeys();
        var after = await SendAsync(anna, whisper, bert.UserId, "nach der Rotation");
        Assert.Equal("nach der Rotation", (await OpenAsync(bert, whisper, anna.UserId, after))?.Text);

        // Started again: the old message comes from the vault.
        bert.Dispose();
        using var restarted = await ClientDevice.SignInAsync(_factory, "bert", bertDirectory);
        Assert.Equal("vor der Rotation", (await OpenAsync(restarted, whisper, anna.UserId, before))?.Text);
        Assert.Equal("nach der Rotation", (await OpenAsync(restarted, whisper, anna.UserId, after))?.Text);

        // After the grace period nothing keeps the old keys.
        restarted.E2ee.ReceiveKeyClock = () => start.AddDays(12);
        await restarted.E2ee.MaintainReceiveKeysAsync();
        Assert.Empty(restarted.E2ee.RetiredReceiveKeyTimes);
        Assert.Equal("vor der Rotation", (await OpenAsync(restarted, whisper, anna.UserId, before))?.Text);
    }

    [Fact]
    public async Task A_living_disappearing_message_keeps_the_old_keys_until_it_is_gone()
    {
        var (anna, bert, whisper) = await TwoInAWhisperAsync();
        using var annaDevice = anna;
        using var bertDevice = bert;
        await anna.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, 86_400);
        var ephemeral = await SendAsync(anna, whisper, bert.UserId, "flüchtig");
        Assert.Equal("flüchtig", (await OpenAsync(bert, whisper, anna.UserId, ephemeral))?.Text);

        var start = DateTimeOffset.UtcNow;
        bert.E2ee.ReceiveKeyClock = () => start.AddDays(8);
        await bert.E2ee.MaintainReceiveKeysAsync();
        bert.E2ee.ReceiveKeyClock = () => start.AddDays(12);
        await bert.E2ee.MaintainReceiveKeysAsync();

        // Its share is sealed for the old keys and stays on the server: the
        // keys stay too.
        var shares = await bert.Api.GetDeviceSharesAsync(bert.E2ee.DeviceId!.Value, 0, 200);
        Assert.True(Assert.Single(shares).Ephemeral);
        Assert.Single(bert.E2ee.RetiredReceiveKeyTimes);

        // The message disappears, its key follows: nothing keeps the old keys.
        var sweeper = _factory.Services.GetRequiredService<DisappearingMessageSweeper>();
        await sweeper.DeleteExpiredAsync(DateTimeOffset.UtcNow.AddDays(2), CancellationToken.None);
        await _factory.Services.GetRequiredService<SenderKeyService>().CleanupAsync(DateTimeOffset.UtcNow.AddDays(3), CancellationToken.None);
        await bert.E2ee.MaintainReceiveKeysAsync();
        Assert.Empty(bert.E2ee.RetiredReceiveKeyTimes);
    }

    [Fact]
    public async Task Ninety_days_end_the_old_keys_whatever_is_still_sealed_for_them()
    {
        var (anna, bert, whisper) = await TwoInAWhisperAsync();
        using var annaDevice = anna;
        using var bertDevice = bert;
        await anna.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, 28 * 86_400);
        var ephemeral = await SendAsync(anna, whisper, bert.UserId, "lange flüchtig");
        Assert.NotNull(await OpenAsync(bert, whisper, anna.UserId, ephemeral));

        var start = DateTimeOffset.UtcNow;
        bert.E2ee.ReceiveKeyClock = () => start.AddDays(8);
        await bert.E2ee.MaintainReceiveKeysAsync();
        Assert.Single(bert.E2ee.RetiredReceiveKeyTimes);

        // 91 days on: the first keys go although their share is still
        // there; the only replaced keys left are the ones replaced just now.
        bert.E2ee.ReceiveKeyClock = () => start.AddDays(8 + 91);
        await bert.E2ee.MaintainReceiveKeysAsync();
        Assert.Equal([start.AddDays(8 + 91)], bert.E2ee.RetiredReceiveKeyTimes);
    }

    [Fact]
    public async Task The_server_takes_new_receive_keys_only_with_a_certificate_of_the_account()
    {
        var (anna, bert, _) = await TwoInAWhisperAsync();
        using var annaDevice = anna;
        using var bertDevice = bert;
        var bertDeviceId = bert.E2ee.DeviceId!.Value;
        var ecdh = E2eeCrypto.GenerateKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();

        // Certified by another identity: refused.
        var foreign = AccountIdentityCrypto.Generate();
        var listed = (await bert.Api.GetMyDeviceKeysAsync()).Single(key => key.DeviceId == bertDeviceId);
        var forged = AccountIdentityCrypto.CertifyDevice(foreign.PrivateKey, bert.UserId, bertDeviceId, ecdh.PublicKey, listed.SigningPublicKey, kem.PublicKey);
        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            bert.Api.RotateReceiveKeysAsync(bertDeviceId, new RotateReceiveKeysRequest(ecdh.PublicKey, kem.PublicKey, forged)));
        Assert.Equal("device_certificate_invalid", refused.Code);

        // Another account's device: not found for this one.
        var notMine = await Assert.ThrowsAsync<ApiException>(() =>
            anna.Api.RotateReceiveKeysAsync(bertDeviceId, new RotateReceiveKeysRequest(ecdh.PublicKey, kem.PublicKey, forged)));
        Assert.Equal(404, notMine.StatusCode);
        var notMyShares = await Assert.ThrowsAsync<ApiException>(() => anna.Api.GetDeviceSharesAsync(bertDeviceId, 0, 10));
        Assert.Equal(404, notMyShares.StatusCode);

        Assert.Equal(listed.PublicKey, (await bert.Api.GetMyDeviceKeysAsync()).Single(key => key.DeviceId == bertDeviceId).PublicKey);
    }

    private async Task<(ClientDevice Anna, ClientDevice Bert, WhisperConversationDto Whisper)> TwoInAWhisperAsync(string? bertDirectory = null)
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var bert = await ClientDevice.SignInAsync(_factory, "bert", bertDirectory);
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        return (anna, bert, whisper);
    }

    private static async Task<WhisperMessageDto> SendAsync(ClientDevice sender, WhisperConversationDto whisper, Guid peerId, string text)
    {
        var nonce = ClientNonce.Create();
        var envelope = await sender.E2ee.EncryptWhisperAsync(whisper.Id, peerId, text, nonce);
        return await sender.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
    }

    private static Task<E2eeWhisperPayload?> OpenAsync(ClientDevice reader, WhisperConversationDto whisper, Guid authorId, WhisperMessageDto message) =>
        reader.E2ee.TryDecryptWhisperAsync(whisper.Id, authorId, message.EncryptedContent, message.ClientNonce, message.SentAt);
}
