using System.Collections.Concurrent;
using System.Security.Cryptography;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// The account's vault and recovery key (see <see cref="AccountVaultCrypto"/>):
/// every sender key a device makes or opens goes into the vault, sealed
/// under the account's vault key, so that every confirmed device reads the
/// whole history; the recovery key lets a new device take over the account
/// when none of the others is left.
/// </summary>
public sealed partial class E2eeService
{
    private const int VaultEntriesPerUpload = 128;

    public const string RecoveryKeyInvalidText = "Das ist kein Wiederherstellungsschlüssel. Er hat 32 Zeichen in Vierergruppen, zum Beispiel ABCD-EFGH-….";
    public const string RecoveryKeyWrongText = "Dieser Wiederherstellungsschlüssel passt nicht zu deinem Konto. Prüfe die Eingabe.";
    public const string RecoveryMissingText = "Für dein Konto ist kein Wiederherstellungsschlüssel hinterlegt.";
    public const string RecoveryKeyOutdatedText = "Dieser Wiederherstellungsschlüssel gehört zu einer früheren Konto-Identität.";

    private readonly ConcurrentDictionary<SenderKeyId, VaultEntryDto> _vaultQueue = new();
    private readonly ConcurrentDictionary<SenderKeyId, byte> _vaulted = new();
    private readonly SemaphoreSlim _vaultGate = new(1, 1);
    private int _vaultFlushQueued;

    /// <summary>
    /// Raised (on any thread) when this device made the account's recovery
    /// key and the user has not said yet that it is kept somewhere safe.
    /// </summary>
    public event Action<string>? RecoveryKeyNeedsKeeping;

    /// <summary>This device holds the account's keys: identity, vault key and recovery key.</summary>
    public bool HoldsAccountKeys => _identity is { } identity && HeldBundle(identity) is not null;

    /// <summary>The user said the recovery key is kept somewhere safe.</summary>
    public bool RecoveryKeyConfirmed => _identity?.RecoveryKeyConfirmed ?? false;

    /// <summary>The recovery key this device holds, after the server confirmed the password.</summary>
    /// <exception cref="ApiException">The password is wrong (<c>current_password_invalid</c>).</exception>
    public async Task<string> RevealRecoveryKeyAsync(string currentPassword, CancellationToken cancellationToken = default)
    {
        var key = _identity?.RecoveryKey ?? throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Schlüssel deines Kontos nicht."));
        await api.CheckPasswordAsync(currentPassword, cancellationToken);
        return key;
    }

    /// <summary>
    /// For a new device when none of the account's other devices is left:
    /// the recovery key opens the account's keys, and the device confirms
    /// itself with them.
    /// </summary>
    public async Task RecoverWithKeyAsync(string? recoveryKey, CancellationToken cancellationToken = default)
    {
        if (_identity is null || session.User?.Id is not { } self)
        {
            throw new InvalidOperationException("The E2EE device key is not ready.");
        }

        var normalized = AccountVaultCrypto.NormalizeRecoveryKey(recoveryKey)
                         ?? throw new E2eeException(AppLocalization.Translate(RecoveryKeyInvalidText));
        var envelope = await api.GetRecoveryEnvelopeAsync(cancellationToken)
                       ?? throw new E2eeException(AppLocalization.Translate(RecoveryMissingText));
        var bundle = AccountVaultCrypto.TryOpenRecovery(envelope.Envelope, normalized, self)
                     ?? throw new E2eeException(AppLocalization.Translate(RecoveryKeyWrongText));
        var serverKey = IdentityKeyOf(await api.GetMyDeviceKeysAsync(cancellationToken));
        var publicKey = AccountIdentityCrypto.PublicKeyOf(bundle.IdentityPrivateKey);
        if (publicKey is null || !string.Equals(publicKey, serverKey, StringComparison.Ordinal))
        {
            throw new E2eeException(AppLocalization.Translate(RecoveryKeyOutdatedText));
        }

        StoreBundle(bundle, publicKey);
        UpdateIdentity(stored => stored.RecoveryKeyConfirmed = true);
        ClientLog.Information("Took the account's keys with the recovery key.");
        await RefreshAccountIdentityAsync(cancellationToken);
    }

    /// <summary>
    /// Brings the vault up to date on a device that holds the account's
    /// keys: takes vault keys sealed for it, makes the first one, and makes
    /// a new one once a device that had the current one was removed. Then
    /// the verifications are brought in line with the vault's record.
    /// </summary>
    public async Task RefreshVaultAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is not { AccountIdentityPublicKey: { } identityKey } identity || session.User?.Id is not { } self)
        {
            return;
        }

        await _vaultGate.WaitAsync(cancellationToken);
        try
        {
            await TakeVaultKeysAsync(identity, self, identityKey, cancellationToken);
            if (HeldBundle(identity) is not { } bundle)
            {
                return;
            }

            var state = await api.GetVaultKeyStateAsync(cancellationToken);
            var own = await api.GetMyDeviceKeysAsync(cancellationToken);
            var active = own.Where(key => key.RevokedAt is null).Select(key => key.DeviceId).ToHashSet();
            // No key yet, one prepared here (a new identity), or a device
            // that had the current one is gone: time for the next one. The
            // device that is gone knew the recovery key too.
            var prepared = bundle.CurrentVaultKey.Version > state.Version;
            var deviceGone = state.Version > 0 && state.Devices.Any(device => !active.Contains(device));
            if (state.Version == 0 || prepared || deviceGone)
            {
                await RotateVaultKeyAsync(identity, self, bundle, state.Version, own, renewRecoveryKey: deviceGone && !prepared, cancellationToken);
            }
            else
            {
                // Devices confirmed since the current key was made hold it
                // (it came with the key bundle); the server learns of them,
                // so that removing one of them makes the next key.
                await SealCurrentVaultKeyForAsync(identity, self, bundle, state, own, cancellationToken);
                if (!identity.RecoveryKeyConfirmed && identity.RecoveryKey is { } recoveryKey)
                {
                    RecoveryKeyNeedsKeeping?.Invoke(recoveryKey);
                }
            }
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or E2eeException)
        {
            ClientLog.Warning(exception, "The vault could not be brought up to date.");
        }
        finally
        {
            _vaultGate.Release();
        }

        QueueVaultFlush();
        await SyncVerificationsAsync(vaultKeysTaken: true, cancellationToken);
        await SyncRecoveryKeyAsync(vaultKeysTaken: true, cancellationToken);
    }

    /// <summary>
    /// A new vault key for every active, confirmed device of the account,
    /// stored in one step with the next revision of the record of the
    /// recovery key and the recovery envelope sealed anew around it: no
    /// device reads the new vault key before the envelope that holds it is
    /// sealed under the right recovery key.
    /// </summary>
    /// <param name="renewRecoveryKey">A device that held the account's keys was removed: it knew the recovery key, so a new one comes with the vault key.</param>
    private async Task RotateVaultKeyAsync(
        LocalIdentity identity,
        Guid self,
        AccountKeyBundle bundle,
        int serverVersion,
        IReadOnlyList<DeviceKeyDto> own,
        bool renewRecoveryKey,
        CancellationToken cancellationToken)
    {
        var identityKey = identity.AccountIdentityPublicKey!;
        var held = bundle.CurrentVaultKey;
        // The first device (or a new identity) prepared the next one already.
        var key = held.Version == serverVersion + 1 ? held : AccountVaultCrypto.NewVaultKey(serverVersion + 1);
        var devices = CertifiedDevices(identity, self, own);
        if (devices.All(device => device.DeviceId != identity.DeviceId))
        {
            // This device is not confirmed (yet): it makes no key for others.
            return;
        }

        var envelopes = devices
            .Select(device =>
            {
                var (box, signature) = AccountVaultCrypto.SealVaultKey(
                    key, self, device.DeviceId, new HybridRecipient(device.PublicKey, device.KemPublicKey), bundle.IdentityPrivateKey);
                return new VaultKeyEnvelopeDto(key.Version, device.DeviceId, box, signature);
            })
            .ToArray();
        var current = LocalRecoveryState(identity)!;
        var recovery = renewRecoveryKey
            ? new RecoveryKeyState(
                AccountVaultCrypto.NewRecoveryKey(), NextRecoveryTime(current.At), RecoveryKeyReason.DeviceRemoved, Kept: false)
            : current;
        var rotated = bundle with
        {
            VaultKeys = [.. bundle.VaultKeys.Where(existing => existing.Version != key.Version), key],
            RecoveryKey = recovery.Key,
            RecoveryKeyKept = recovery.Kept
        };
        long revision;
        for (var attempt = 1; ; attempt++)
        {
            var expected = (await api.GetVaultRecordAsync(VaultRecordKinds.Recovery, cancellationToken))?.Revision ?? 0;
            try
            {
                await api.PutVaultKeyAsync(
                    new PutVaultKeyRequest(
                        identity.DeviceId,
                        key.Version,
                        envelopes,
                        RecoveryRecordRequest(identity, self, key, recovery, expected, rotated)),
                    cancellationToken);
                revision = expected + 1;
                break;
            }
            catch (ApiException exception) when (exception.Code == "vault_key_conflict")
            {
                // Another device of the account was faster; its key (and
                // the recovery key that came with it) reach this one with
                // the next look.
                return;
            }
            catch (ApiException exception) when (exception.Code == "vault_record_outdated" && attempt < RecoverySyncAttempts)
            {
                // Another device wrote the record meanwhile; the new vault
                // key was not stored, so this one tries again on top of it.
            }
        }

        StoreBundle(rotated, identityKey);
        TakeRecoveryState(recovery, revision, written: true);
        ClientLog.Information(
            "Vault key version {Version} handed to {Count} devices{Renewed}.",
            key.Version,
            envelopes.Length,
            renewRecoveryKey ? ", with a new recovery key" : string.Empty);
        if (!recovery.Kept)
        {
            RecoveryKeyNeedsKeeping?.Invoke(recovery.Key);
        }
    }

    /// <summary>The current vault key, sealed for confirmed devices that have no envelope of it.</summary>
    private async Task SealCurrentVaultKeyForAsync(
        LocalIdentity identity,
        Guid self,
        AccountKeyBundle bundle,
        VaultKeyStateDto state,
        IReadOnlyList<DeviceKeyDto> own,
        CancellationToken cancellationToken)
    {
        var key = bundle.VaultKeys.FirstOrDefault(held => held.Version == state.Version);
        if (key is null)
        {
            return;
        }

        var envelopes = CertifiedDevices(identity, self, own)
            .Where(device => !state.Devices.Contains(device.DeviceId))
            .Select(device =>
            {
                var (box, signature) = AccountVaultCrypto.SealVaultKey(
                    key, self, device.DeviceId, new HybridRecipient(device.PublicKey, device.KemPublicKey), bundle.IdentityPrivateKey);
                return new VaultKeyEnvelopeDto(key.Version, device.DeviceId, box, signature);
            })
            .ToArray();
        if (envelopes.Length > 0)
        {
            await api.PutVaultKeyAsync(new PutVaultKeyRequest(identity.DeviceId, key.Version, envelopes), cancellationToken);
        }
    }

    /// <summary>The account's active devices its identity confirmed (this one included, once it is).</summary>
    private static DeviceKeyDto[] CertifiedDevices(LocalIdentity identity, Guid self, IReadOnlyList<DeviceKeyDto> own) =>
        [
            .. own.Where(device => device.RevokedAt is null &&
                                   AccountIdentityCrypto.IsCertified(
                                       identity.AccountIdentityPublicKey,
                                       device.IdentitySignature,
                                       self,
                                       device.DeviceId,
                                       device.PublicKey,
                                       device.SigningPublicKey,
                                       device.KemPublicKey))
        ];

    /// <summary>Takes the vault keys sealed for this device that it does not hold yet.</summary>
    private async Task TakeVaultKeysAsync(LocalIdentity identity, Guid self, string identityKey, CancellationToken cancellationToken)
    {
        var held = identity.VaultKeys.Select(key => key.Version).ToHashSet();
        var envelopes = await api.GetVaultKeysAsync(identity.DeviceId, cancellationToken);
        var receiveKeys = OwnReceiveKeys(identity).ToArray();
        var taken = envelopes
            .Where(envelope => !held.Contains(envelope.Version))
            .Select(envelope => receiveKeys
                .Select(keys => AccountVaultCrypto.TryOpenVaultKey(
                    envelope.Version, envelope.Box, envelope.Signature, self, identity.DeviceId, keys, identityKey))
                .FirstOrDefault(key => key is not null))
            .OfType<VaultKey>()
            .ToArray();
        if (taken.Length > 0)
        {
            UpdateIdentity(stored => stored.VaultKeys.AddRange(taken.Select(StoredVaultKey.Of)));
        }
    }

    /// <summary>Notes a sender key for the vault; it goes up shortly, together with others.</summary>
    private void QueueVaultEntry(SenderKeyId id, Guid senderUserId, string kind, ReadOnlySpan<byte> root)
    {
        if (_vaulted.ContainsKey(id) ||
            _identity is not { } identity ||
            session.User?.Id is not { } self ||
            identity.VaultKeys.Count == 0)
        {
            return;
        }

        var key = identity.VaultKeys.MaxBy(stored => stored.Version)!.ToVaultKey();
        try
        {
            var entry = new VaultEntryRef(self, id.ConversationId, senderUserId, id.DeviceId, id.KeyId, kind);
            _vaultQueue[id] = new VaultEntryDto(id.ConversationId, id.DeviceId, id.KeyId, key.Version, AccountVaultCrypto.SealEntry(key, entry, root));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key.Key);
        }

        QueueVaultFlush();
    }

    private void QueueVaultFlush()
    {
        if (_vaultQueue.IsEmpty || Interlocked.Exchange(ref _vaultFlushQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            Interlocked.Exchange(ref _vaultFlushQueued, 0);
            await FlushVaultEntriesAsync();
        });
    }

    private async Task FlushVaultEntriesAsync()
    {
        if (_identity is not { } identity)
        {
            return;
        }

        var pending = _vaultQueue.ToArray();
        foreach (var part in pending.Chunk(VaultEntriesPerUpload))
        {
            try
            {
                await api.PutVaultEntriesAsync(
                    new PutVaultEntriesRequest(identity.DeviceId, [.. part.Select(item => item.Value)]),
                    CancellationToken.None);
                foreach (var (id, entry) in part)
                {
                    _vaultQueue.TryRemove(new KeyValuePair<SenderKeyId, VaultEntryDto>(id, entry));
                    _vaulted[id] = 0;
                }
            }
            catch (Exception exception) when (exception is ApiException or HttpRequestException or TaskCanceledException)
            {
                // Kept for the next attempt (the next key that comes up).
                ClientLog.Warning(exception, "Sender keys could not be put into the vault.");
                return;
            }
        }
    }

    /// <summary>The sender keys the vault holds of these, opened with the vault keys this device holds.</summary>
    private async Task<int> TakeFromVaultAsync(
        Guid conversationId,
        IReadOnlyCollection<(SenderKeyId Id, Guid SenderUserId)> wanted,
        string kind,
        CancellationToken cancellationToken)
    {
        if (wanted.Count == 0 || _identity is not { } identity || identity.VaultKeys.Count == 0 || session.User?.Id is not { } self)
        {
            return 0;
        }

        var found = 0;
        var keys = identity.VaultKeys.ToDictionary(stored => stored.Version, stored => stored.ToVaultKey());
        try
        {
            foreach (var part in wanted.Chunk(MaxKeysPerQuery))
            {
                var entries = await api.QueryVaultEntriesAsync(
                    new VaultEntryQueryRequest(conversationId, [.. part.Select(item => new SenderKeyRef(item.Id.DeviceId, item.Id.KeyId))]),
                    cancellationToken);
                foreach (var (id, senderUserId) in part)
                {
                    var entry = entries.FirstOrDefault(item => item.SenderDeviceId == id.DeviceId && item.KeyId == id.KeyId);
                    if (entry is null || !keys.TryGetValue(entry.Version, out var key))
                    {
                        continue;
                    }

                    var reference = new VaultEntryRef(self, conversationId, senderUserId, id.DeviceId, id.KeyId, kind);
                    if (AccountVaultCrypto.TryOpenEntry(key, reference, entry.Box) is { } root)
                    {
                        _vaulted[id] = 0;
                        RememberSenderKey(id, root);
                        found++;
                    }
                }
            }
        }
        finally
        {
            foreach (var key in keys.Values)
            {
                CryptographicOperations.ZeroMemory(key.Key);
            }
        }

        return found;
    }

    /// <summary>The account's keys this device holds, or null if it lacks a part.</summary>
    private static AccountKeyBundle? HeldBundle(LocalIdentity identity) =>
        identity is { AccountIdentityPrivateKey: { } identityKey, RecoveryKey: { } recoveryKey } && identity.VaultKeys.Count > 0
            ? new AccountKeyBundle(
                identityKey,
                [.. identity.VaultKeys.Select(stored => stored.ToVaultKey())],
                recoveryKey,
                identity.RecoveryKeyConfirmed)
            : null;

    /// <summary>Takes the account's keys: the identity, the vault keys (added to those held) and the recovery key.</summary>
    private void StoreBundle(AccountKeyBundle bundle, string identityPublicKey)
    {
        UpdateIdentity(stored =>
        {
            stored.AccountIdentityPrivateKey = bundle.IdentityPrivateKey;
            stored.AccountIdentityPublicKey = identityPublicKey;
            var held = stored.VaultKeys.Select(key => key.Version).ToHashSet();
            stored.VaultKeys.AddRange(bundle.VaultKeys.Where(key => !held.Contains(key.Version)).Select(StoredVaultKey.Of));
            // Kept once is kept: the device that hands the keys over says
            // whether the owner confirmed this recovery key already.
            var sameKey = string.Equals(stored.RecoveryKey, bundle.RecoveryKey, StringComparison.Ordinal);
            stored.RecoveryKeyConfirmed = sameKey
                ? stored.RecoveryKeyConfirmed || bundle.RecoveryKeyKept
                : bundle.RecoveryKeyKept;
            if (!sameKey)
            {
                // Since when it is the account's, and why, the vault's record
                // says; until this device read it, the key counts as oldest.
                stored.RecoveryKeyAt = DateTimeOffset.MinValue;
                stored.RecoveryKeyReason = RecoveryKeyReason.Created;
            }

            stored.RecoveryKey = bundle.RecoveryKey;
        });
        if (_identityUserId is { } userId)
        {
            _ledger.SetOwnIdentity(userId, identityPublicKey);
        }
    }

    /// <summary>The account's first device: an identity, the first vault key and the recovery key.</summary>
    private void EnsureLocalAccountKeys()
    {
        if (_identity is { AccountIdentityPrivateKey: not null, AccountIdentityPublicKey: not null, RecoveryKey: not null } existing &&
            existing.VaultKeys.Count > 0)
        {
            return;
        }

        var pair = AccountIdentityCrypto.Generate();
        StoreBundle(
            new AccountKeyBundle(pair.PrivateKey, [AccountVaultCrypto.NewVaultKey(1)], AccountVaultCrypto.NewRecoveryKey()),
            pair.PublicKey);
        UpdateIdentity(stored =>
        {
            stored.RecoveryKeyConfirmed = false;
            stored.RecoveryKeyAt = NextRecoveryTime(DateTimeOffset.MinValue);
            stored.RecoveryKeyReason = RecoveryKeyReason.Created;
        });
    }

    /// <summary>Changes the local identity and writes it to the key store, in one step.</summary>
    private void UpdateIdentity(Action<LocalIdentity> change)
    {
        lock (_storeGate)
        {
            if (_identity is not { } identity || _identityUserId is not { } userId)
            {
                return;
            }

            change(identity);
            RememberLedgerIn(identity);
            PersistIdentity(identity, userId);
        }
    }

    /// <summary>A vault key as the key store keeps it.</summary>
    private sealed class StoredVaultKey
    {
        public int Version { get; set; }
        public string Key { get; set; } = string.Empty;

        public static StoredVaultKey Of(VaultKey key) => new() { Version = key.Version, Key = Convert.ToBase64String(key.Key) };

        public VaultKey ToVaultKey() => new(Version, Convert.FromBase64String(Key));
    }
}
