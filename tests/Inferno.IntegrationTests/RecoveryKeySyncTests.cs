using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The recovery key follows the account and leaves with a removed device,
/// with real clients against the server: every device shows the key that
/// opens the recovery envelope, removing a device that held the account's
/// keys makes a new one together with the new vault key, and renewing the
/// account identity keeps the history.
/// </summary>
public sealed class RecoveryKeySyncTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Sign-ins, identity changes and key requests of several devices from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000",
        ["Inferno:RateLimits:PublicTokenLimit"] = "10000",
        ["Inferno:RateLimits:PublicTokensPerPeriod"] = "10000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_renewed_recovery_key_shows_on_every_device_and_so_does_keeping_it()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        Assert.Equal(
            await phone.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password),
            await tablet.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password));

        var renewed = await phone.E2ee.RenewRecoveryKeyAsync(ClientDevice.Password);
        var offered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        tablet.E2ee.RecoveryKeyNeedsKeeping += key => offered.TrySetResult(key);
        await tablet.E2ee.SyncRecoveryKeyAsync();

        Assert.Equal(renewed, await tablet.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password));
        Assert.Equal(renewed, await offered.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(RecoveryKeyReason.Renewed, tablet.E2ee.RecoveryKeyReason);
        Assert.False(tablet.E2ee.RecoveryKeyConfirmed);

        // Kept on the phone is kept on the tablet.
        phone.E2ee.ConfirmRecoveryKeyKept();
        await phone.E2ee.SyncRecoveryKeyAsync();
        await tablet.E2ee.SyncRecoveryKeyAsync();
        Assert.True(tablet.E2ee.RecoveryKeyConfirmed);
        Assert.Equal(renewed, await tablet.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password));

        // The envelope opens with the key every device shows, and only with it.
        var envelope = await phone.Api.GetRecoveryEnvelopeAsync();
        Assert.NotNull(AccountVaultCrypto.TryOpenRecovery(envelope!.Envelope, renewed, phone.UserId));
    }

    [Fact]
    public async Task Removing_a_device_makes_a_new_recovery_key_together_with_the_vault_key()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var laptop = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, laptop);
        var known = await laptop.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        var laptopKey = laptop.E2ee.NewestVaultKey!;
        phone.E2ee.ConfirmRecoveryKeyKept();
        await phone.E2ee.SyncRecoveryKeyAsync();

        var offered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.E2ee.RecoveryKeyNeedsKeeping += key => offered.TrySetResult(key);
        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: laptop.E2ee.DeviceId!.Value));
        await phone.E2ee.RefreshVaultAsync();

        var renewed = await phone.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        Assert.NotEqual(known, renewed);
        Assert.Equal(renewed, await offered.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(RecoveryKeyReason.DeviceRemoved, phone.E2ee.RecoveryKeyReason);
        Assert.False(phone.E2ee.RecoveryKeyConfirmed);

        // What the laptop knew opens nothing that came after it: neither the
        // envelope (which holds the new vault key) nor the record.
        var state = await phone.Api.GetVaultKeyStateAsync();
        Assert.Equal(2, state.Version);
        var envelope = await phone.Api.GetRecoveryEnvelopeAsync();
        Assert.Null(AccountVaultCrypto.TryOpenRecovery(envelope!.Envelope, known, phone.UserId));
        var bundle = AccountVaultCrypto.TryOpenRecovery(envelope.Envelope, renewed, phone.UserId);
        Assert.NotNull(bundle);
        Assert.Equal(2, bundle.CurrentVaultKey.Version);
        var record = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Recovery);
        Assert.Equal(2, record!.Version);
        Assert.Null(AccountVaultCrypto.TryOpenRecord(laptopKey, phone.UserId, VaultRecordKinds.Recovery, record.Revision, record.Box));

        // A new device takes the account with the new key only.
        using var replacement = await ClientDevice.SignInAsync(_factory, "anna");
        await Assert.ThrowsAsync<E2eeException>(() => replacement.E2ee.RecoverWithKeyAsync(known));
        await replacement.E2ee.RecoverWithKeyAsync(renewed);
        Assert.Equal(AccountIdentityStatus.Certified, replacement.E2ee.IdentityStatus);
        Assert.Equal(2, replacement.E2ee.NewestVaultKey!.Version);
    }

    [Fact]
    public async Task The_server_keeps_the_envelope_and_the_record_of_the_recovery_key_together()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        var record = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Recovery);
        Assert.NotNull(record);
        Assert.Equal(1, record.Version);
        var box = Convert.ToBase64String(new byte[64]);
        var deviceId = phone.E2ee.DeviceId!.Value;

        // The record of the recovery key never comes without its envelope,
        // and no other record comes with one.
        var withoutEnvelope = await Assert.ThrowsAsync<ApiException>(() => phone.Api.PutVaultRecordAsync(
            VaultRecordKinds.Recovery, new PutVaultRecordRequest(deviceId, record.Revision, 1, box)));
        Assert.Equal("vault_request_invalid", withoutEnvelope.Code);
        var trustWithEnvelope = await Assert.ThrowsAsync<ApiException>(() => phone.Api.PutVaultRecordAsync(
            VaultRecordKinds.Trust, new PutVaultRecordRequest(deviceId, 0, 1, box, "envelope")));
        Assert.Equal("vault_request_invalid", trustWithEnvelope.Code);

        // A stale revision stores neither.
        var before = await phone.Api.GetRecoveryEnvelopeAsync();
        var stale = await Assert.ThrowsAsync<ApiException>(() => phone.Api.PutVaultRecordAsync(
            VaultRecordKinds.Recovery, new PutVaultRecordRequest(deviceId, record.Revision - 1 + 5, 1, box, "another envelope")));
        Assert.Equal("vault_record_outdated", stale.Code);
        Assert.Equal(before!.Envelope, (await phone.Api.GetRecoveryEnvelopeAsync())!.Envelope);
    }

    [Fact]
    public async Task Renewing_the_account_identity_keeps_the_history_and_leaves_the_old_keys_behind()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var desktop = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        await PairAsync(phone, desktop);
        var whisper = await bert.Api.GetOrCreateWhisperAsync(phone.UserId);
        var older = await SendWhisperAsync(bert, whisper, phone.UserId, "vor dem Diebstahl");
        Assert.Equal("vor dem Diebstahl", (await ReadWhisperAsync(phone, older))?.Text);
        await WaitForVaultAsync(phone, older);
        var oldFingerprint = phone.E2ee.AccountIdentityFingerprint;
        var oldRecoveryKey = await phone.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        Assert.NotNull(await bert.E2ee.GetSafetyNumberAsync(phone.UserId));

        // Not without the password.
        var refused = await Assert.ThrowsAsync<ApiException>(() => phone.E2ee.RenewAccountIdentityAsync("not-the-password-of-anna"));
        Assert.Equal("current_password_invalid", refused.Code);

        await phone.E2ee.RenewAccountIdentityAsync(ClientDevice.Password);

        Assert.Equal(AccountIdentityStatus.Certified, phone.E2ee.IdentityStatus);
        Assert.NotEqual(oldFingerprint, phone.E2ee.AccountIdentityFingerprint);
        Assert.Equal(RecoveryKeyReason.IdentityRenewed, phone.E2ee.RecoveryKeyReason);
        var renewedKey = await phone.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        Assert.NotEqual(oldRecoveryKey, renewedKey);
        Assert.Equal("vor dem Diebstahl", (await ReadWhisperAsync(phone, older))?.Text);

        // The other device held the old identity: it asks the owner.
        await desktop.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Replaced, desktop.E2ee.IdentityStatus);

        // Bert sees a change to confirm.
        await bert.E2ee.GetSafetyNumberAsync(phone.UserId);
        Assert.Contains(phone.UserId, bert.E2ee.PendingDeviceChanges);

        // A device confirmed now reads the history from the vault.
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        Assert.Equal("vor dem Diebstahl", (await ReadWhisperAsync(tablet, older))?.Text);

        // So does one set up with the new recovery key; the old one opens nothing.
        using var replacement = await ClientDevice.SignInAsync(_factory, "anna");
        await Assert.ThrowsAsync<E2eeException>(() => replacement.E2ee.RecoverWithKeyAsync(oldRecoveryKey));
        await replacement.E2ee.RecoverWithKeyAsync(renewedKey);
        Assert.Equal(phone.E2ee.AccountIdentityFingerprint, replacement.E2ee.AccountIdentityFingerprint);
        Assert.Equal("vor dem Diebstahl", (await ReadWhisperAsync(replacement, older))?.Text);
    }

    private static async Task PairAsync(ClientDevice holder, ClientDevice added)
    {
        await holder.E2ee.RefreshAccountIdentityAsync();
        added.E2ee.ShowDevicePairingQr();
        await holder.E2ee.ApproveDeviceByQrAsync(added.E2ee.Pairing.QrText);
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
        Assert.True(added.E2ee.HoldsAccountKeys);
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
