using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The account's vault and recovery key with real clients: a device added
/// later reads the history it has no shares of, removing a device makes a
/// new vault key, and the recovery key takes over the account without any
/// of the old devices.
/// </summary>
public sealed class VaultTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task The_First_Device_Makes_The_Vault_And_The_Recovery_Key()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");

        var state = await anna.Api.GetVaultKeyStateAsync();
        Assert.Equal(1, state.Version);
        Assert.Equal([anna.E2ee.DeviceId!.Value], state.Devices);
        Assert.True(anna.E2ee.HoldsAccountKeys);
        Assert.False(anna.E2ee.RecoveryKeyConfirmed);
        Assert.NotNull(await anna.Api.GetRecoveryEnvelopeAsync());

        // Shown again only with the password.
        var refused = await Assert.ThrowsAsync<ApiException>(() => anna.E2ee.RevealRecoveryKeyAsync("not-the-password-of-anna"));
        Assert.Equal("current_password_invalid", refused.Code);
        var recoveryKey = await anna.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        Assert.NotNull(AccountVaultCrypto.NormalizeRecoveryKey(recoveryKey));
        anna.E2ee.ConfirmRecoveryKeyKept();
        Assert.True(anna.E2ee.RecoveryKeyConfirmed);
    }

    [Fact]
    public async Task A_Device_Added_Later_Reads_The_History_From_The_Vault()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var older = await SendWhisperAsync(bert, whisper, anna.UserId, "bevor das Tablet kam");
        Assert.Equal("bevor das Tablet kam", (await ReadWhisperAsync(anna, older))?.Text);
        await WaitForVaultAsync(anna, older);

        // Anna's tablet is confirmed by her phone. Bert's key was handed to
        // the devices of that time; the tablet has no share of it.
        anna.E2ee.ConfirmRecoveryKeyKept();
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(anna, tablet);

        Assert.Equal("bevor das Tablet kam", (await ReadWhisperAsync(tablet, older))?.Text);
        Assert.True(tablet.E2ee.HoldsAccountKeys);

        // The recovery key was kept already: the tablet does not ask again.
        Assert.True(tablet.E2ee.RecoveryKeyConfirmed);
    }

    [Fact]
    public async Task Removing_A_Device_Makes_A_New_Vault_Key_It_Does_Not_Get()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);

        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: tablet.E2ee.DeviceId!.Value));
        await phone.E2ee.RefreshVaultAsync();

        var state = await phone.Api.GetVaultKeyStateAsync();
        Assert.Equal(2, state.Version);
        Assert.Equal([phone.E2ee.DeviceId!.Value], state.Devices);
        Assert.DoesNotContain(
            await phone.Api.GetVaultKeysAsync(tablet.E2ee.DeviceId!.Value),
            envelope => envelope.Version == 2);
    }

    [Fact]
    public async Task The_Recovery_Key_Takes_Over_The_Account_Without_Any_Old_Device()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var older = await SendWhisperAsync(bert, whisper, anna.UserId, "vor dem Verlust");
        Assert.Equal("vor dem Verlust", (await ReadWhisperAsync(anna, older))?.Text);
        await WaitForVaultAsync(anna, older);
        var recoveryKey = await anna.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);

        // Anna's phone is lost; a new phone has only the recovery key.
        using var replacement = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, replacement.E2ee.IdentityStatus);
        Assert.Equal(
            E2eeService.RecoveryKeyInvalidText,
            (await Assert.ThrowsAsync<E2eeException>(() => replacement.E2ee.RecoverWithKeyAsync("1234"))).Message);
        Assert.Equal(
            E2eeService.RecoveryKeyWrongText,
            (await Assert.ThrowsAsync<E2eeException>(() => replacement.E2ee.RecoverWithKeyAsync(AccountVaultCrypto.NewRecoveryKey()))).Message);

        await replacement.E2ee.RecoverWithKeyAsync(recoveryKey.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal));

        Assert.Equal(AccountIdentityStatus.Certified, replacement.E2ee.IdentityStatus);
        Assert.Equal(anna.E2ee.AccountIdentityFingerprint, replacement.E2ee.AccountIdentityFingerprint);
        Assert.Equal("vor dem Verlust", (await ReadWhisperAsync(replacement, older))?.Text);

        // Bert's safety number with Anna did not change.
        Assert.Equal(await bert.E2ee.GetSafetyNumberAsync(anna.UserId), await bert.E2ee.GetSafetyNumberAsync(replacement.UserId));
    }

    [Fact]
    public async Task A_Renewed_Recovery_Key_Replaces_The_Old_One()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var old = await anna.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);

        var renewed = await anna.E2ee.RenewRecoveryKeyAsync(ClientDevice.Password);
        Assert.NotEqual(old, renewed);
        Assert.False(anna.E2ee.RecoveryKeyConfirmed);

        using var replacement = await ClientDevice.SignInAsync(_factory, "anna");
        await Assert.ThrowsAsync<E2eeException>(() => replacement.E2ee.RecoverWithKeyAsync(old));
        await replacement.E2ee.RecoverWithKeyAsync(renewed);
        Assert.Equal(AccountIdentityStatus.Certified, replacement.E2ee.IdentityStatus);
    }

    private static async Task PairAsync(ClientDevice holder, ClientDevice added)
    {
        await holder.E2ee.RefreshAccountIdentityAsync();
        added.E2ee.ShowDevicePairingQr();
        await holder.E2ee.ApproveDeviceByQrAsync(added.E2ee.Pairing.QrText);
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
    }

    /// <summary>Waits until the account's vault holds the key of a message (it goes up shortly after the key is opened).</summary>
    private static async Task WaitForVaultAsync(ClientDevice device, WhisperMessageDto message)
    {
        var header = E2eeV2Crypto.TryReadHeader(message.EncryptedContent);
        Assert.NotNull(header);
        var query = new VaultEntryQueryRequest(message.ConversationId, [new SenderKeyRef(header.SenderDeviceId, header.KeyId)]);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if ((await device.Api.QueryVaultEntriesAsync(query)).Count > 0)
            {
                return;
            }

            await Task.Delay(200);
        }

        Assert.Fail("The vault did not receive the sender key in time.");
    }

    private async Task<(ClientDevice Anna, ClientDevice Bert, WhisperConversationDto Whisper)> WhisperAsync()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var bert = await ClientDevice.SignInAsync(_factory, "bert");
        return (anna, bert, await anna.Api.GetOrCreateWhisperAsync(bert.UserId));
    }

    private static async Task<WhisperMessageDto> SendWhisperAsync(ClientDevice sender, WhisperConversationDto whisper, Guid peer, string text)
    {
        var nonce = ClientNonce.Create();
        var envelope = await sender.E2ee.EncryptWhisperAsync(whisper.Id, peer, text, nonce);
        return await sender.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
    }

    private static Task<E2eeWhisperPayload?> ReadWhisperAsync(ClientDevice reader, WhisperMessageDto message) =>
        reader.E2ee.TryDecryptWhisperAsync(
            message.ConversationId, message.AuthorId, message.EncryptedContent!, message.ClientNonce, message.SentAt);
}
