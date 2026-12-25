using System.Security.Cryptography;
using System.Text.Json;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// The recovery key that follows the account. Which key is current, since
/// when, why, and whether the owner keeps it, goes into the account's vault
/// as one record (<see cref="VaultRecordKinds.Recovery"/>), sealed under the
/// vault key; the server stores it only together with the recovery envelope
/// sealed under that very key. Every confirmed device reads it, so that
/// "show the recovery key" shows the one that opens the envelope, on every
/// device. A new vault key always comes with a new revision of the record
/// (<see cref="RotateVaultKeyAsync"/>), and once a device that held the
/// account's keys is removed, with a new recovery key: the removed device
/// knew the previous one.
/// </summary>
public sealed partial class E2eeService
{
    public const string RecoveryKeyNotStoredText = "Der neue Wiederherstellungsschlüssel ließ sich nicht speichern. Versuche es noch einmal.";

    /// <summary>How often one write tries again after another device of the account wrote first.</summary>
    private const int RecoverySyncAttempts = 4;

    private readonly SemaphoreSlim _recoverySyncGate = new(1, 1);
    private int _recoverySyncQueued;

    /// <summary>The newest revision of the vault's record of the recovery key this device read or wrote.</summary>
    internal long RecoveryRecordRevision => _identity?.RecoveryRecordRevision ?? 0;

    /// <summary>Why the account has the recovery key this device holds.</summary>
    public RecoveryKeyReason RecoveryKeyReason => _identity?.RecoveryKeyReason ?? RecoveryKeyReason.Created;

    /// <summary>
    /// Brings this device's recovery key and the vault's record in line: it
    /// reads the record, takes the newer key (and whether it is kept), and
    /// writes back what the record lacks. One run at a time; what goes wrong
    /// is logged, not thrown.
    /// </summary>
    public Task SyncRecoveryKeyAsync(CancellationToken cancellationToken = default) =>
        SyncRecoveryKeyAsync(vaultKeysTaken: false, cancellationToken);

    /// <summary>Both records of the vault: the verifications and the recovery key.</summary>
    public async Task SyncVaultRecordsAsync(CancellationToken cancellationToken = default)
    {
        await SyncVerificationsAsync(vaultKeysTaken: false, cancellationToken);
        await SyncRecoveryKeyAsync(vaultKeysTaken: true, cancellationToken);
    }

    /// <param name="vaultKeysTaken">The vault keys sealed for this device were just taken.</param>
    private async Task SyncRecoveryKeyAsync(bool vaultKeysTaken, CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        await _recoverySyncGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; !await SyncRecoveryKeyOnceAsync(takeVaultKeys: attempt > 1 || !vaultKeysTaken, cancellationToken); attempt++)
            {
                if (attempt == RecoverySyncAttempts)
                {
                    ClientLog.Warning("The recovery key did not go into the vault: other devices of the account kept writing first.");
                    break;
                }
            }
        }
        catch (Exception exception) when (
            exception is ApiException or HttpRequestException or E2eeException or JsonException or IOException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            ClientLog.Warning(exception, "The recovery key could not be brought in line with the account's vault.");
        }
        finally
        {
            _recoverySyncGate.Release();
        }
    }

    private void QueueRecoverySync(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _recoverySyncQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            Interlocked.Exchange(ref _recoverySyncQueued, 0);
            await SyncRecoveryKeyAsync();
        });
    }

    /// <returns>False when another device wrote first or made a new vault key: worth another try.</returns>
    private async Task<bool> SyncRecoveryKeyOnceAsync(bool takeVaultKeys, CancellationToken cancellationToken)
    {
        if (!await PrepareRecordSyncAsync(takeVaultKeys, cancellationToken) ||
            _identity is not { } identity ||
            _identityUserId is not { } self ||
            LocalRecoveryState(identity) is not { } ours)
        {
            return true;
        }

        var keys = VaultKeysHeld(identity);
        try
        {
            var newest = keys.MaxBy(key => key.Version)!;
            var record = await api.GetVaultRecordAsync(VaultRecordKinds.Recovery, cancellationToken);
            if (record is not null && record.Version > newest.Version)
            {
                // Sealed under a vault key this device does not hold yet.
                return true;
            }

            var held = record is null ? null : OpenRecoveryRecord(newest, self, record);
            var merged = held is null ? ours : RecoveryDocument.Newer(ours, held);
            if (held is not null)
            {
                TakeRecoveryState(merged, record!.Revision);
                if (RecoveryDocument.SameAs(merged, held))
                {
                    return true;
                }
            }

            return await WriteRecoveryRecordAsync(identity, self, newest, merged, record?.Revision ?? 0, cancellationToken);
        }
        finally
        {
            ZeroKeys(keys);
        }
    }

    /// <summary>
    /// Makes a new recovery key: the server keeps the account's keys under
    /// the new one only, the previous one opens nothing from then on, and
    /// every device of the account shows the new one.
    /// </summary>
    public async Task<string> RenewRecoveryKeyAsync(string currentPassword, CancellationToken cancellationToken = default)
    {
        if (_identity is not { } identity || HeldBundle(identity) is null || session.User?.Id is not { } self)
        {
            throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Schlüssel deines Kontos nicht."));
        }

        await api.CheckPasswordAsync(currentPassword, cancellationToken);
        await _recoverySyncGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; attempt <= RecoverySyncAttempts; attempt++)
            {
                // The identity in use, as the key store holds it now.
                if (_identity is not { } current || HeldBundle(current) is null)
                {
                    break;
                }

                identity = current;
                await TakeVaultKeysUnderGateAsync(identity, self, cancellationToken);
                var keys = VaultKeysHeld(identity);
                try
                {
                    var newest = keys.MaxBy(key => key.Version)!;
                    var record = await api.GetVaultRecordAsync(VaultRecordKinds.Recovery, cancellationToken);
                    if (record is not null && record.Version > newest.Version)
                    {
                        continue;
                    }

                    // The new key comes after whatever the account has now.
                    var ours = LocalRecoveryState(identity)!;
                    var after = record is not null && OpenRecoveryRecord(newest, self, record) is { } held
                        ? RecoveryDocument.Newer(ours, held).At
                        : ours.At;
                    var renewed = new RecoveryKeyState(
                        AccountVaultCrypto.NewRecoveryKey(), NextRecoveryTime(after), RecoveryKeyReason.Renewed, Kept: false);
                    if (await WriteRecoveryRecordAsync(identity, self, newest, renewed, record?.Revision ?? 0, cancellationToken))
                    {
                        ClientLog.Information("Made a new recovery key for the account.");
                        return renewed.Key;
                    }
                }
                finally
                {
                    ZeroKeys(keys);
                }
            }
        }
        finally
        {
            _recoverySyncGate.Release();
        }

        throw new E2eeException(AppLocalization.Translate(RecoveryKeyNotStoredText));
    }

    /// <summary>The user keeps the recovery key somewhere safe: every device of the account stops asking.</summary>
    public void ConfirmRecoveryKeyKept()
    {
        UpdateIdentity(stored => stored.RecoveryKeyConfirmed = true);
        QueueRecoverySync(TimeSpan.Zero);
    }

    /// <summary>
    /// Writes <paramref name="state"/> as the next revision of the record,
    /// with the recovery envelope sealed under its key around every key this
    /// device holds; on success this device holds it too.
    /// </summary>
    /// <returns>False when another device wrote first or made a new vault key.</returns>
    private async Task<bool> WriteRecoveryRecordAsync(
        LocalIdentity identity,
        Guid self,
        VaultKey vaultKey,
        RecoveryKeyState state,
        long expected,
        CancellationToken cancellationToken)
    {
        var bundle = HeldBundle(identity)! with { RecoveryKey = state.Key, RecoveryKeyKept = state.Kept };
        var request = RecoveryRecordRequest(identity, self, vaultKey, state, expected, bundle);
        try
        {
            await api.PutVaultRecordAsync(VaultRecordKinds.Recovery, request, cancellationToken);
        }
        catch (ApiException exception) when (exception.Code is "vault_record_outdated" or "vault_key_outdated")
        {
            return false;
        }

        TakeRecoveryState(state, expected + 1, written: true);
        return true;
    }

    /// <summary>The next revision of the record of the recovery key, sealed under <paramref name="vaultKey"/>, with its envelope.</summary>
    private static PutVaultRecordRequest RecoveryRecordRequest(
        LocalIdentity identity,
        Guid self,
        VaultKey vaultKey,
        RecoveryKeyState state,
        long expected,
        AccountKeyBundle bundle)
    {
        var box = AccountVaultCrypto.SealRecord(
            vaultKey, self, VaultRecordKinds.Recovery, expected + 1, RecoveryDocument.Serialize(state));
        return new PutVaultRecordRequest(
            identity.DeviceId, expected, vaultKey.Version, box, AccountVaultCrypto.SealRecovery(bundle, self));
    }

    /// <summary>
    /// The state in the vault's record, if it counts: sealed under the newest
    /// vault key, not older than what this device saw before, and opening as
    /// exactly this account's record of this revision. Null otherwise; this
    /// device then writes over it.
    /// </summary>
    private RecoveryKeyState? OpenRecoveryRecord(VaultKey newest, Guid self, VaultRecordDto record)
    {
        if (record.Revision < RecoveryRecordRevision)
        {
            ClientLog.Warning(
                "The vault names revision {Revision} of the recovery key, older than {Seen} seen before; it is not taken.",
                record.Revision,
                RecoveryRecordRevision);
            return null;
        }

        if (record.Version != newest.Version)
        {
            ClientLog.Information("The vault's record of the recovery key is sealed under an older vault key; it is written anew.");
            return null;
        }

        var plaintext = AccountVaultCrypto.TryOpenRecord(newest, self, VaultRecordKinds.Recovery, record.Revision, record.Box);
        if (plaintext is null)
        {
            ClientLog.Warning("The vault's record of the recovery key does not open as this account's; it is written anew.");
            return null;
        }

        try
        {
            return RecoveryDocument.TryParse(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Takes the recovery key the account's record names. A key this device
    /// did not hold that nobody said is kept is offered to the owner.
    /// </summary>
    /// <param name="written">This device just wrote it: it offers nothing, the caller shows it.</param>
    private void TakeRecoveryState(RecoveryKeyState state, long revision, bool written = false)
    {
        var keyChanged = false;
        UpdateIdentity(stored =>
        {
            keyChanged = !string.Equals(stored.RecoveryKey, state.Key, StringComparison.Ordinal);
            stored.RecoveryKey = state.Key;
            stored.RecoveryKeyAt = state.At;
            stored.RecoveryKeyReason = state.Reason;
            stored.RecoveryKeyConfirmed = state.Kept;
            stored.RecoveryRecordRevision = written ? revision : Math.Max(stored.RecoveryRecordRevision, revision);
        });
        if (keyChanged)
        {
            ClientLog.Information("The account's recovery key changed ({Reason}).", state.Reason);
        }

        if (keyChanged && !state.Kept && !written)
        {
            RecoveryKeyNeedsKeeping?.Invoke(state.Key);
        }
    }

    /// <summary>This device's recovery key as the record would say it; null while it holds none.</summary>
    private static RecoveryKeyState? LocalRecoveryState(LocalIdentity identity) =>
        identity.RecoveryKey is { } key
            ? new RecoveryKeyState(key, identity.RecoveryKeyAt, identity.RecoveryKeyReason, identity.RecoveryKeyConfirmed)
            : null;

    /// <summary>Now, but always after <paramref name="previous"/>, so that a new key wins even where the clocks of the account's devices disagree.</summary>
    private static DateTimeOffset NextRecoveryTime(DateTimeOffset previous)
    {
        var now = DateTimeOffset.UtcNow;
        return previous < now ? now : previous == DateTimeOffset.MaxValue ? previous : previous.AddTicks(1);
    }

    /// <summary>
    /// Whether this device may read and write the vault's records: it holds
    /// the account's keys and its identity is the one the server names. With
    /// <paramref name="takeVaultKeys"/>, it takes the vault keys sealed for it
    /// first (another device may have made a new one).
    /// </summary>
    private async Task<bool> PrepareRecordSyncAsync(bool takeVaultKeys, CancellationToken cancellationToken)
    {
        if (_identity is not { AccountIdentityPublicKey: not null } identity ||
            _identityUserId is not { } self ||
            session.User?.Id != self ||
            IdentityStatus != AccountIdentityStatus.Certified ||
            HeldBundle(identity) is null)
        {
            return false;
        }

        if (takeVaultKeys)
        {
            await TakeVaultKeysUnderGateAsync(identity, self, cancellationToken);
        }

        return true;
    }

    private async Task TakeVaultKeysUnderGateAsync(LocalIdentity identity, Guid self, CancellationToken cancellationToken)
    {
        if (identity.AccountIdentityPublicKey is not { } identityKey)
        {
            return;
        }

        await _vaultGate.WaitAsync(cancellationToken);
        try
        {
            await TakeVaultKeysAsync(identity, self, identityKey, cancellationToken);
        }
        finally
        {
            _vaultGate.Release();
        }
    }

    /// <summary>Copies of the vault keys this device holds; the caller zeroes them.</summary>
    private VaultKey[] VaultKeysHeld(LocalIdentity identity)
    {
        lock (_storeGate)
        {
            return [.. identity.VaultKeys.Select(stored => stored.ToVaultKey())];
        }
    }

    private static void ZeroKeys(IEnumerable<VaultKey> keys)
    {
        foreach (var key in keys)
        {
            CryptographicOperations.ZeroMemory(key.Key);
        }
    }
}
